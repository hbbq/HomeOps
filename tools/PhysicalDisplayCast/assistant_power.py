"""HomeOps Google Assistant transport for one guarded TV power-off request."""

import argparse
import ctypes
from ctypes import wintypes
import json
import logging
import os
from pathlib import Path
import sys
import tempfile
import time

SCOPE = "https://www.googleapis.com/auth/assistant-sdk-prototype"
TOKEN_URI = "https://oauth2.googleapis.com/token"
AUTH_URIS = {
    "https://accounts.google.com/o/oauth2/auth",
    "https://accounts.google.com/o/oauth2/v2/auth",
}
ASSISTANT_ENDPOINT = "embeddedassistant.googleapis.com"
LANGUAGES = ("en-GB", "en-US")
MAX_CREDENTIAL_BYTES = 16_384
REFRESH_BUDGET_SECONDS = 16
MAX_REFRESH_REQUESTS = 2
ASSIST_DEADLINE_SECONDS = 18
COMMIT = b"off\n"


class PowerFailure(Exception):
    """Fixed diagnostics for the parent process, with no provider data."""

    def __init__(self, outcome, authentication="unavailable"):
        super().__init__(outcome)
        self.outcome = outcome
        self.authentication = authentication


class DataBlob(ctypes.Structure):
    _fields_ = [("size", wintypes.DWORD), ("data", ctypes.c_void_p)]


def dpapi(data, *, decrypt=False):
    """Protect account credentials with Windows CurrentUser DPAPI and no UI."""
    if sys.platform != "win32":
        raise PowerFailure("credential-unreadable", "unreadable")

    crypt32 = ctypes.WinDLL("crypt32", use_last_error=True)
    kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
    operation = crypt32.CryptUnprotectData if decrypt else crypt32.CryptProtectData
    operation.argtypes = [
        ctypes.POINTER(DataBlob), ctypes.c_void_p, ctypes.c_void_p,
        ctypes.c_void_p, ctypes.c_void_p, wintypes.DWORD, ctypes.POINTER(DataBlob),
    ]
    operation.restype = wintypes.BOOL
    kernel32.LocalFree.argtypes = [ctypes.c_void_p]
    kernel32.LocalFree.restype = ctypes.c_void_p

    buffer = ctypes.create_string_buffer(data)
    source = DataBlob(len(data), ctypes.addressof(buffer))
    output = DataBlob()
    try:
        # CRYPTPROTECT_UI_FORBIDDEN. Omit LOCAL_MACHINE to bind to the Windows user.
        if not operation(ctypes.byref(source), None, None, None, None, 1, ctypes.byref(output)):
            raise PowerFailure("credential-unreadable", "unreadable")
        return ctypes.string_at(output.data, output.size)
    finally:
        ctypes.memset(buffer, 0, ctypes.sizeof(buffer))
        if output.data:
            ctypes.memset(output.data, 0, output.size)
            kernel32.LocalFree(output.data)


def checkout_root():
    checkout = None
    for parent in Path(__file__).resolve().parents:
        if (parent / "WORKSPACE.md").is_file() and (parent / "HomeOps" / "HomeOps.sln").is_file():
            return parent
        if checkout is None and (parent / "HomeOps.sln").is_file():
            checkout = parent
    return checkout


def credential_file():
    local = os.environ.get("LOCALAPPDATA")
    if not local or not Path(local).is_absolute():
        raise PowerFailure("credential-unreadable", "unreadable")
    profile = Path(local).resolve()
    store = (profile / "BQ" / "ChromecastAssistant" / "credentials.dpapi").resolve()
    checkout = checkout_root()
    if not store.is_relative_to(profile) or checkout and store.is_relative_to(checkout):
        raise PowerFailure("credential-unreadable", "unreadable")
    return store


def read_refresh_credentials(path):
    try:
        with path.open("rb") as file:
            protected = file.read(MAX_CREDENTIAL_BYTES + 1)
        if not 0 < len(protected) <= MAX_CREDENTIAL_BYTES:
            raise ValueError()
        data = json.loads(dpapi(protected, decrypt=True))
        keys = {"client_id", "client_secret", "refresh_token"}
        if not isinstance(data, dict) or data.keys() != keys or any(
            not isinstance(value, str) or not value.strip() for value in data.values()
        ):
            raise ValueError()
        return data
    except FileNotFoundError:
        raise PowerFailure("credential-missing", "missing") from None
    except (OSError, ValueError):
        raise PowerFailure("credential-unreadable", "unreadable") from None


def save_refresh_credentials(path, credentials):
    data = {
        "client_id": credentials.client_id,
        "client_secret": credentials.client_secret,
        "refresh_token": credentials.refresh_token,
    }
    temporary = None
    try:
        protected = dpapi(json.dumps(data).encode("utf-8"))
        if len(protected) > MAX_CREDENTIAL_BYTES:
            raise ValueError()
        path.parent.mkdir(parents=True, exist_ok=True)
        with tempfile.NamedTemporaryFile(dir=path.parent, delete=False) as file:
            temporary = Path(file.name)
            file.write(protected)
            file.flush()
            os.fsync(file.fileno())
        temporary.replace(path)
        temporary = None
    except (OSError, PowerFailure, ValueError):
        raise PowerFailure("credential-write-failed") from None
    finally:
        if temporary is not None:
            try:
                temporary.unlink(missing_ok=True)
            except OSError:
                pass


def authorize(client_path, destination):
    from google_auth_oauthlib.flow import InstalledAppFlow

    client_path = client_path.expanduser().resolve()
    checkout = checkout_root()
    if checkout and client_path.is_relative_to(checkout):
        raise PowerFailure("invalid-client-file")

    try:
        with client_path.open("rb") as file:
            encoded = file.read(65_537)
        if len(encoded) > 65_536:
            raise ValueError()
        config = json.loads(encoded.decode("utf-8-sig"))
        desktop = config["installed"]
        if desktop["auth_uri"] not in AUTH_URIS or desktop["token_uri"] != TOKEN_URI:
            raise ValueError()
    except (OSError, ValueError, TypeError, KeyError):
        raise PowerFailure("invalid-client-file") from None

    # Verify DPAPI works before prompting for browser consent.
    check = b"HomeOps Assistant DPAPI check"
    if dpapi(dpapi(check), decrypt=True) != check:
        raise PowerFailure("credential-unreadable", "unreadable")
    flow = InstalledAppFlow.from_client_config(
        {"installed": desktop}, [SCOPE], autogenerate_code_verifier=True,
    )
    with flow.oauth2session:
        flow.oauth2session.trust_env = False
        credentials = flow.run_local_server(
            host="127.0.0.1", port=0, authorization_prompt_message=None,
            success_message="The OAuth redirect arrived. Return to the console to check its result.",
            open_browser=True, prompt="consent", timeout_seconds=300,
        )
    if not credentials.refresh_token:
        raise PowerFailure("reauthorization-required", "reauthorization-required")
    save_refresh_credentials(destination, credentials)


def refresh(path):
    import requests
    from google.auth.exceptions import RefreshError, TransportError
    from google.auth.transport.requests import Request
    from google.oauth2.credentials import Credentials

    values = read_refresh_credentials(path)
    credentials = Credentials(token=None, token_uri=TOKEN_URI, scopes=[SCOPE], **values)
    deadline = time.monotonic() + REFRESH_BUDGET_SECONDS
    attempts = 0

    with requests.Session() as session:
        session.trust_env = False
        request = Request(session=session)

        def bounded_request(url, **kwargs):
            nonlocal attempts
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                raise TimeoutError()
            if url != TOKEN_URI or attempts >= MAX_REFRESH_REQUESTS:
                raise PowerFailure("refresh-failed")
            attempts += 1
            kwargs["timeout"] = (min(4, remaining), min(7, remaining))
            kwargs["allow_redirects"] = False
            return request(url, **kwargs)

        try:
            credentials.refresh(bounded_request)
        except RefreshError as error:
            response = error.args[-1] if error.args else None
            if isinstance(response, dict) and response.get("error") == "invalid_grant":
                raise PowerFailure("reauthorization-required", "reauthorization-required") from None
            raise PowerFailure("refresh-failed") from None
        except TimeoutError:
            raise PowerFailure("timeout") from None
        except TransportError as error:
            outcome = "timeout" if isinstance(error.__cause__, requests.Timeout) else "refresh-failed"
            raise PowerFailure(outcome) from None

    if not credentials.token or not credentials.refresh_token:
        raise PowerFailure("refresh-failed")
    if credentials.refresh_token != values["refresh_token"]:
        save_refresh_credentials(path, credentials)
    return credentials.token


def prepare_off(token, receiver_name, language):
    import grpc
    from google.assistant.embedded.v1alpha2 import (
        embedded_assistant_pb2 as messages,
        embedded_assistant_pb2_grpc as service,
    )

    config = messages.AssistConfig(
        audio_out_config=messages.AudioOutConfig(
            encoding=messages.AudioOutConfig.MP3, sample_rate_hertz=24000, volume_percentage=100,
        ),
        dialog_state_in=messages.DialogStateIn(language_code=language, is_new_conversation=True),
        device_config=messages.DeviceConfig(device_id="default", device_model_id="default"),
        text_query="Turn off the TV on " + receiver_name,
    )
    credentials = grpc.composite_channel_credentials(
        grpc.ssl_channel_credentials(), grpc.access_token_call_credentials(token),
    )

    def submit():
        try:
            # One request on the same SDK endpoint and message shape as the investigation.
            with grpc.secure_channel(
                ASSISTANT_ENDPOINT, credentials,
                options=(("grpc.enable_retries", 0), ("grpc.enable_http_proxy", 0)),
            ) as channel:
                assistant = service.EmbeddedAssistantStub(channel)
                request = messages.AssistRequest(config=config)
                for _ in assistant.Assist(iter((request,)), timeout=ASSIST_DEADLINE_SECONDS):
                    pass
        except grpc.RpcError as error:
            code = error.code()
            if code == grpc.StatusCode.DEADLINE_EXCEEDED:
                raise PowerFailure("timeout", "ready") from None
            if code == grpc.StatusCode.UNAUTHENTICATED:
                raise PowerFailure("reauthorization-required", "reauthorization-required") from None
            if code in {
                grpc.StatusCode.PERMISSION_DENIED, grpc.StatusCode.INVALID_ARGUMENT,
                grpc.StatusCode.FAILED_PRECONDITION, grpc.StatusCode.NOT_FOUND,
                grpc.StatusCode.UNIMPLEMENTED, grpc.StatusCode.RESOURCE_EXHAUSTED,
            }:
                raise PowerFailure("service-rejected", "ready") from None
            raise PowerFailure("transport-unknown", "ready") from None

    return submit


def emit(writer, outcome, authentication):
    line = json.dumps({"outcome": outcome, "authentication": authentication}, separators=(",", ":"))
    writer.write(line.encode("ascii") + b"\n")
    writer.flush()


def valid_receiver_name(value):
    return (
        isinstance(value, str) and 1 <= len(value) <= 64
        and value[0].isalnum() and value[-1].isalnum()
        and all(character.isalnum() or character in (" ", "-") for character in value)
        and "  " not in value
    )


class SafeArgumentParser(argparse.ArgumentParser):
    def error(self, _message):
        raise PowerFailure("invalid-request")


def get_args(argv):
    parser = SafeArgumentParser(description=__doc__, allow_abbrev=False)
    actions = parser.add_subparsers(dest="action", required=True)
    for action in ("check-auth", "off"):
        command = actions.add_parser(action, allow_abbrev=False)
        command.add_argument("--receiver-name", required=action == "off")
        command.add_argument("--language", choices=LANGUAGES, default="en-GB")
    actions.add_parser("authorize", allow_abbrev=False).add_argument("--client", type=Path, required=True)
    args = parser.parse_args(argv)
    if getattr(args, "receiver_name", None) is not None and not valid_receiver_name(args.receiver_name):
        raise PowerFailure("invalid-request")
    return args


def run(argv, reader, writer):
    committed = False
    try:
        args = get_args(argv)
        destination = credential_file()
        if args.action == "authorize":
            authorize(args.client, destination)
            emit(writer, "authorized", "ready")
            return

        token = refresh(destination)
        if args.action == "check-auth":
            emit(writer, "authenticated", "ready")
            return

        submit = prepare_off(token, args.receiver_name, args.language)
        emit(writer, "ready", "ready")
        if reader.readline(len(COMMIT) + 1) != COMMIT:
            emit(writer, "cancelled", "ready")
            return

        committed = True
        submit()
        emit(writer, "request-completed", "ready")
    except PowerFailure as error:
        emit(writer, error.outcome, error.authentication)
    except ImportError:
        emit(writer, "dependency-error", "unavailable")
    except Exception:
        # SDK exceptions can carry URLs, tokens or response text.
        if committed:
            emit(writer, "transport-unknown", "ready")
        else:
            emit(writer, "refresh-failed", "unavailable")


if __name__ == "__main__":
    logging.disable(logging.CRITICAL)
    os.environ.pop("GRPC_TRACE", None)
    run(sys.argv[1:], sys.stdin.buffer, sys.stdout.buffer)
