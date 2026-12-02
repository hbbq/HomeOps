import io
import json
from pathlib import Path
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import Mock, patch, sentinel

import assistant_power as power


OFF = ["off", "--receiver-name", "Kontor", "--language", "en-GB"]
FIXTURE = {
    "client_id": "test-client",
    "client_secret": "fixture-secret",
    "refresh_token": "fixture-refresh-token",
}


def outcomes(stream):
    return [json.loads(line) for line in stream.getvalue().splitlines()]


class ProtocolTests(unittest.TestCase):
    def setUp(self):
        path_patch = patch.object(power, "credential_file", return_value=sentinel.credential_file)
        refresh_patch = patch.object(power, "refresh", return_value="fixture-access-token")
        self.prepare = patch.object(power, "prepare_off")
        path_patch.start()
        self.refresh = refresh_patch.start()
        self.prepare = self.prepare.start()
        self.addCleanup(patch.stopall)

    def test_authentication_refresh_only(self):
        writer = io.BytesIO()
        power.run(["check-auth"], io.BytesIO(b"off\n"), writer)
        self.refresh.assert_called_once_with(sentinel.credential_file)
        self.prepare.assert_not_called()
        self.assertEqual(outcomes(writer), [{"outcome": "authenticated", "authentication": "ready"}])

    def test_no_submission_until_ready_frame_and_exact_commit(self):
        writer = io.BytesIO()
        submit = Mock(side_effect=lambda: self.assertEqual(
            outcomes(writer), [{"outcome": "ready", "authentication": "ready"}],
        ))
        self.prepare.return_value = submit
        power.run(OFF, io.BytesIO(b"off\n"), writer)
        self.prepare.assert_called_once_with("fixture-access-token", "Kontor", "en-GB")
        submit.assert_called_once_with()
        self.assertEqual(outcomes(writer)[-1],
                         {"outcome": "request-completed", "authentication": "ready"})
        self.assertNotIn(b"fixture-access-token", writer.getvalue())

    def test_end_of_input_wrong_action_and_incomplete_commit_never_submit(self):
        for command in (b"", b"on\n", b"off", b"off\r\n", b"off \n", b"off2\n"):
            with self.subTest(command=command):
                writer = io.BytesIO()
                self.prepare.reset_mock()
                power.run(OFF, io.BytesIO(command), writer)
                self.prepare.return_value.assert_not_called()
                self.assertEqual(outcomes(writer)[-1], {"outcome": "cancelled", "authentication": "ready"})

    def test_refresh_failure_stops_before_ready_or_assistant(self):
        for result, state in (
            ("credential-missing", "missing"),
            ("credential-unreadable", "unreadable"),
            ("reauthorization-required", "reauthorization-required"),
            ("refresh-failed", "unavailable"),
        ):
            with self.subTest(result=result):
                self.refresh.side_effect = power.PowerFailure(result, state)
                writer = io.BytesIO()
                power.run(OFF, io.BytesIO(b"off\n"), writer)
                self.assertEqual(outcomes(writer), [{"outcome": result, "authentication": state}])
        self.prepare.assert_not_called()

    def test_missing_dependency_stops_before_commit(self):
        writer = io.BytesIO()
        self.prepare.side_effect = ImportError("private exception text")
        power.run(OFF, io.BytesIO(b"off\n"), writer)
        self.assertEqual(outcomes(writer), [{"outcome": "dependency-error", "authentication": "unavailable"}])

    def test_unknown_postcommit_exception_is_sanitized_and_not_retried(self):
        writer = io.BytesIO()
        self.prepare.return_value.side_effect = RuntimeError("private exception text")
        power.run(OFF, io.BytesIO(b"off\n"), writer)
        self.prepare.return_value.assert_called_once_with()
        self.assertEqual(outcomes(writer)[-1], {"outcome": "transport-unknown", "authentication": "ready"})

    def test_cli_rejects_non_english_unsafe_target_and_other_action(self):
        for args in (
            ["off", "--receiver-name", "Kontor", "--language", "sv-SE"],
            ["off", "--receiver-name", "Kontor\nanother command"], ["on", "--receiver-name", "Kontor"],
            ["off", "--receiver-name", "-x"], ["off", "--receiver-name", "A" * 65],
        ):
            with self.subTest(args=args):
                writer = io.BytesIO()
                power.run(args, io.BytesIO(b"off\n"), writer)
                self.assertEqual(outcomes(writer), [{"outcome": "invalid-request", "authentication": "unavailable"}])
        self.refresh.assert_not_called()


class CredentialsTests(unittest.TestCase):
    def test_existing_format_missing_and_corrupt_file(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "credentials.dpapi"
            with self.assertRaises(power.PowerFailure) as missing:
                power.read_refresh_credentials(path)
            self.assertEqual((missing.exception.outcome, missing.exception.authentication),
                             ("credential-missing", "missing"))
            path.write_bytes(b"simulated-dpapi-ciphertext")
            with patch.object(power, "dpapi", return_value=json.dumps(FIXTURE).encode()) as decrypt:
                self.assertEqual(power.read_refresh_credentials(path), FIXTURE)
                decrypt.assert_called_once_with(b"simulated-dpapi-ciphertext", decrypt=True)
            with patch.object(power, "dpapi", return_value=b'{"refresh_token":"incomplete"}'):
                with self.assertRaises(power.PowerFailure) as unreadable:
                    power.read_refresh_credentials(path)
                self.assertEqual((unreadable.exception.outcome, unreadable.exception.authentication),
                                 ("credential-unreadable", "unreadable"))

    def test_refresh_replaces_blob_atomically_and_writes_only_protected_data(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "credentials.dpapi"
            path.write_bytes(b"original")
            values = dict(FIXTURE, refresh_token="fixture-rotated-token")
            with patch.object(power, "dpapi", return_value=b"encrypted-rotated") as protect:
                power.save_refresh_credentials(path, SimpleNamespace(**values))
            self.assertEqual(json.loads(protect.call_args.args[0]), values)
            self.assertEqual(path.read_bytes(), b"encrypted-rotated")
            self.assertEqual(list(path.parent.iterdir()), [path])

    def test_failed_replace_preserves_original_blob_and_removes_temp_file(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "credentials.dpapi"
            path.write_bytes(b"original")
            with patch.object(power, "dpapi", return_value=b"encrypted-rotated"):
                with patch.object(Path, "replace", side_effect=PermissionError()):
                    with self.assertRaises(power.PowerFailure) as failed:
                        power.save_refresh_credentials(path, SimpleNamespace(**FIXTURE))
            self.assertEqual(failed.exception.outcome, "credential-write-failed")
            self.assertEqual(path.read_bytes(), b"original")
            self.assertEqual(list(path.parent.iterdir()), [path])

    def test_credential_path_uses_existing_windows_profile_location(self):
        with tempfile.TemporaryDirectory() as directory:
            with patch.dict(power.os.environ, {"LOCALAPPDATA": directory}):
                self.assertEqual(power.credential_file(),
                                 Path(directory) / "BQ" / "ChromecastAssistant" / "credentials.dpapi")


    def test_authorize_uses_pkce_loopback_and_does_not_print_the_oauth_url(self):
        import requests

        with tempfile.TemporaryDirectory() as directory:
            client = Path(directory) / "client.json"
            client.write_text(json.dumps({"installed": {
                "auth_uri": "https://accounts.google.com/o/oauth2/v2/auth",
                "token_uri": power.TOKEN_URI,
            }, "web": {"token_uri": "https://example.invalid/token"}}), encoding="utf-8")
            flow = Mock()
            flow.oauth2session = requests.Session()
            flow.run_local_server.return_value = SimpleNamespace(**FIXTURE)
            with patch.object(power, "dpapi", side_effect=lambda value, **_: value):
                with patch.object(power, "save_refresh_credentials") as save:
                    with patch("google_auth_oauthlib.flow.InstalledAppFlow.from_client_config",
                               return_value=flow) as create:
                        power.authorize(client, sentinel.credential_file)
            self.assertEqual(set(create.call_args.args[0]), {"installed"})
            self.assertEqual(create.call_args.args[1], [power.SCOPE])
            self.assertTrue(create.call_args.kwargs["autogenerate_code_verifier"])
            options = flow.run_local_server.call_args.kwargs
            self.assertEqual(options["host"], "127.0.0.1")
            self.assertEqual(options["port"], 0)
            self.assertIsNone(options["authorization_prompt_message"])
            save.assert_called_once_with(sentinel.credential_file, flow.run_local_server.return_value)

    def test_authorize_rejects_non_google_endpoints_before_opening_browser(self):
        with tempfile.TemporaryDirectory() as directory:
            client = Path(directory) / "client.json"
            client.write_text(json.dumps({"installed": {
                "auth_uri": "https://accounts.google.com/o/oauth2/v2/auth",
                "token_uri": "https://example.invalid/token",
            }}), encoding="utf-8")
            with patch("google_auth_oauthlib.flow.InstalledAppFlow.from_client_config") as create:
                with self.assertRaises(power.PowerFailure) as failure:
                    power.authorize(client, sentinel.credential_file)
            create.assert_not_called()
            self.assertEqual(failure.exception.outcome, "invalid-client-file")



class GoogleTransportTests(unittest.TestCase):
    def oauth(self, response):
        return SimpleNamespace(status=response[0], data=json.dumps(response[1]).encode())

    def test_invalid_grant_requires_authorization_without_secret_details(self):
        oauth_error = self.oauth((400, {"error": "invalid_grant", "error_description": "private text"}))
        with patch.object(power, "read_refresh_credentials", return_value=FIXTURE):
            with patch("google.auth.transport.requests.Request.__call__", return_value=oauth_error) as network:
                with self.assertRaises(power.PowerFailure) as failure:
                    power.refresh(sentinel.credential_file)
        self.assertEqual(str(failure.exception), "reauthorization-required")
        self.assertEqual(failure.exception.authentication, "reauthorization-required")
        network.assert_called_once()

    def test_oauth_only_uses_fixed_endpoint_and_saves_rotated_grant(self):
        reply = self.oauth((200, {"access_token": "new-access", "refresh_token": "rotated", "expires_in": 3600}))
        with patch.object(power, "read_refresh_credentials", return_value=FIXTURE):
            with patch.object(power, "save_refresh_credentials") as save:
                with patch("google.auth.transport.requests.Request.__call__", return_value=reply) as network:
                    self.assertEqual(power.refresh(sentinel.credential_file), "new-access")
        network.assert_called_once()
        kwargs = network.call_args.kwargs
        self.assertEqual(network.call_args.args[0], power.TOKEN_URI)
        self.assertFalse(kwargs["allow_redirects"])
        self.assertEqual(kwargs["method"], "POST")
        save.assert_called_once()
        self.assertEqual(save.call_args.args[0], sentinel.credential_file)
        self.assertEqual(save.call_args.args[1].refresh_token, "rotated")

    def test_oauth_retry_cap(self):
        reply = self.oauth((503, {"error": "temporarily_unavailable"}))
        with patch.object(power, "read_refresh_credentials", return_value=FIXTURE):
            with patch("time.sleep"):
                with patch("google.auth.transport.requests.Request.__call__", return_value=reply) as network:
                    with self.assertRaises(power.PowerFailure) as failure:
                        power.refresh(sentinel.credential_file)
        self.assertEqual(str(failure.exception), "refresh-failed")
        self.assertEqual(network.call_count, power.MAX_REFRESH_REQUESTS)

    def test_oauth_timeout_is_distinct_from_rejected_grant(self):
        import requests
        from google.auth.exceptions import TransportError

        error = TransportError("private exception text")
        error.__cause__ = requests.Timeout("private exception text")
        with patch.object(power, "read_refresh_credentials", return_value=FIXTURE):
            with patch("google.auth.transport.requests.Request.__call__", side_effect=error):
                with self.assertRaises(power.PowerFailure) as failure:
                    power.refresh(sentinel.credential_file)
        self.assertEqual((failure.exception.outcome, failure.exception.authentication),
                         ("timeout", "unavailable"))

    def test_sdk_off_request_uses_fixed_endpoint_and_disables_grpc_retries(self):
        stub_path = "google.assistant.embedded.v1alpha2.embedded_assistant_pb2_grpc.EmbeddedAssistantStub"
        with patch("grpc.secure_channel") as channel, patch(stub_path) as stub:
            submit = power.prepare_off("fixture-access-token", "Kontor", "en-GB")
            channel.assert_not_called()
            submit()
            stub.return_value.Assist.assert_called_once()
            request, = tuple(stub.return_value.Assist.call_args.args[0])
            self.assertEqual(request.config.text_query, "Turn off the TV on Kontor")
            self.assertEqual(request.config.dialog_state_in.language_code, "en-GB")
            self.assertTrue(request.config.dialog_state_in.is_new_conversation)
            self.assertEqual(request.config.device_config.device_id, "default")
            self.assertEqual(stub.return_value.Assist.call_args.kwargs["timeout"], power.ASSIST_DEADLINE_SECONDS)
            self.assertEqual(channel.call_args.args[0], power.ASSISTANT_ENDPOINT)
            self.assertIn(("grpc.enable_retries", 0), channel.call_args.kwargs["options"])

    def test_sdk_failure_categories_have_no_response_text(self):
        import grpc

        class Rejection(grpc.RpcError):
            def __init__(self, status):
                super().__init__("private response text")
                self.status = status

            def code(self):
                return self.status

        stub_path = "google.assistant.embedded.v1alpha2.embedded_assistant_pb2_grpc.EmbeddedAssistantStub"
        for code, result, state in (
            (grpc.StatusCode.DEADLINE_EXCEEDED, "timeout", "ready"),
            (grpc.StatusCode.UNAUTHENTICATED, "reauthorization-required", "reauthorization-required"),
            (grpc.StatusCode.PERMISSION_DENIED, "service-rejected", "ready"),
            (grpc.StatusCode.UNAVAILABLE, "transport-unknown", "ready"),
        ):
            with self.subTest(code=code):
                with patch("grpc.secure_channel"), patch(stub_path) as stub:
                    stub.return_value.Assist.side_effect = Rejection(code)
                    submit = power.prepare_off("fixture-access-token", "Kontor", "en-GB")
                    with self.assertRaises(power.PowerFailure) as failure:
                        submit()
                    stub.return_value.Assist.assert_called_once()
                    self.assertEqual((str(failure.exception), failure.exception.authentication), (result, state))


if __name__ == "__main__":
    unittest.main()
