"""HomeOps Chromecast transport. The host owns policy and session evidence."""

from __future__ import annotations

import argparse
from dataclasses import dataclass
import http.client
from importlib.metadata import PackageNotFoundError, version
from ipaddress import IPv4Address, IPv4Network
import json
import logging
from queue import Empty, Queue
import re
import ssl
import sys
import time
from urllib.parse import urlsplit
from uuid import UUID


CAST_APP = "5C3F0A3C"
CAST_NAMESPACE = "urn:x-cast:es.offd.dashcast"
BACKDROP_APP = "E8C28D3C"
CAST_SERVICE = "_googlecast._tcp.local."
CAST_PORT = 8009
MAX_FRAME = 2048
PRIVATE_NETWORKS = tuple(IPv4Network(value) for value in ("10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16"))
APP_PATTERN = re.compile(r"[0-9A-F]{8}")
SESSION_PATTERN = re.compile(r"[0-9A-Za-z._-]{1,96}")
TRANSPORT_PATTERN = re.compile(r"[0-9A-Za-z._:-]{1,128}")
LAUNCH_PATTERN = re.compile(r"[0-9a-f]{32}")


class CastFailure(Exception):
    def __init__(self, outcome):
        super().__init__(outcome)
        self.outcome = outcome


@dataclass(frozen=True)
class Target:
    receiver: str
    identity: UUID
    name: str
    gateway: str
    interface: str

    @classmethod
    def from_args(cls, args):
        peer = private_address(args.receiver_address)
        gateway = urlsplit(args.gateway_origin)
        if gateway.scheme != "http" or not gateway.hostname:
            raise ValueError("invalid origin")
        interface = private_address(gateway.hostname)
        port = gateway.port
        origin = f"http://{interface}" + (f":{port}" if port is not None else "")
        if origin != args.gateway_origin or port == 0 or interface == peer:
            raise ValueError("invalid origin")
        identity = UUID(args.receiver_id)
        if not identity.int or not args.receiver_name.strip() or len(args.receiver_name) > 128:
            raise ValueError("invalid identity")
        return cls(peer, identity, args.receiver_name, origin, interface)


def private_address(value):
    parsed = IPv4Address(value)
    if str(parsed) != value or not any(parsed in network for network in PRIVATE_NETWORKS):
        raise ValueError("invalid address")
    return str(parsed)


@dataclass(frozen=True)
class Status:
    state: str
    app: str | None = None
    session: str | None = None
    transport: str | None = None
    dashcast: bool = False

    def same_session(self, other):
        return (self.app, self.session, self.transport) == (other.app, other.session, other.transport)


UNKNOWN = Status("unknown")
IDLE = Status("idle")


def matches(pattern, value):
    return isinstance(value, str) and pattern.fullmatch(value) is not None


def parse_status(reply):
    if not isinstance(reply, dict) or reply.get("type") != "RECEIVER_STATUS":
        return UNKNOWN
    status = reply.get("status")
    if not isinstance(status, dict):
        return UNKNOWN
    apps = status.get("applications")
    if apps == [] or ("applications" not in status and isinstance(status.get("volume"), dict)):
        return IDLE
    if not isinstance(apps, list) or len(apps) != 1 or not isinstance(apps[0], dict):
        return UNKNOWN
    app = apps[0]
    app_id, session, transport = (app.get(key) for key in ("appId", "sessionId", "transportId"))
    if not matches(APP_PATTERN, app_id) or not matches(SESSION_PATTERN, session) or not matches(TRANSPORT_PATTERN, transport):
        return UNKNOWN
    if app_id == BACKDROP_APP:
        return Status("idle", app_id, session, transport)
    namespaces = app.get("namespaces")
    dashcast = app_id == CAST_APP and isinstance(namespaces, list) and any(
        isinstance(item, dict) and item.get("name") == CAST_NAMESPACE for item in namespaces
    )
    return Status("active", app_id, session, transport, dashcast)


def discover(target):
    from zeroconf import IPVersion, ServiceBrowser, ServiceStateChange, Zeroconf

    results = Queue(maxsize=32)

    def discovered(zeroconf, service_type, name, state_change):
        if state_change not in (ServiceStateChange.Added, ServiceStateChange.Updated):
            return
        try:
            info = zeroconf.get_service_info(service_type, name, timeout=800)
            raw = info.properties.get(b"id") if info else None
            if not isinstance(raw, bytes) or UUID(raw.decode("ascii")) != target.identity:
                return
            addresses = info.parsed_addresses(IPVersion.V4Only)
            if not addresses:
                return
            outcome = "ok" if target.receiver in addresses and info.port == CAST_PORT else "peer-mismatch"
            if not results.full():
                results.put_nowait(outcome)
        except (ValueError, OSError):
            return

    zeroconf = Zeroconf(interfaces=[target.interface], ip_version=IPVersion.V4Only)
    try:
        browser = ServiceBrowser(zeroconf, CAST_SERVICE, handlers=[discovered])
        try:
            outcome = results.get(timeout=5)
        except Empty as error:
            raise CastFailure("not-discovered") from error
        finally:
            browser.cancel()
    finally:
        zeroconf.close()
    if outcome != "ok":
        raise CastFailure(outcome)


def verify_identity(target):
    # The receiver's setup API uses a device certificate. Match its stable ID and name
    # at the configured IP after independent discovery, with no redirects or proxy.
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
    context.check_hostname = False
    context.verify_mode = ssl.CERT_NONE
    connection = http.client.HTTPSConnection(target.receiver, 8443, timeout=3, context=context)
    try:
        connection.request("GET", "/setup/eureka_info?params=device_info,name")
        response = connection.getresponse()
        if response.status != 200:
            raise CastFailure("identity-mismatch")
        data = response.read(32769)
        if len(data) > 32768:
            raise CastFailure("identity-mismatch")
        status = json.loads(data)
        device = status.get("device_info", status)
        if UUID(device.get("ssdp_udn", "")) != target.identity or device.get("name", status.get("name")) != target.name:
            raise CastFailure("identity-mismatch")
        if device.get("capabilities", {}).get("display_supported") is False:
            raise CastFailure("identity-mismatch")
        return device.get("model_name")
    except (ValueError, TypeError, AttributeError) as error:
        raise CastFailure("identity-mismatch") from error
    finally:
        connection.close()


class CastConnection:
    """One bounded connection to the verified address, with direct session-targeted messages."""

    def __init__(self, target):
        from pychromecast import Chromecast
        from pychromecast.const import CAST_TYPE_CHROMECAST
        from pychromecast.models import CastInfo, HostServiceInfo

        self.target = target
        discover(target)
        model = verify_identity(target)
        cast_info = CastInfo(
            {HostServiceInfo(target.receiver, CAST_PORT)}, target.identity, model, target.name,
            target.receiver, CAST_PORT, CAST_TYPE_CHROMECAST, None,
        )
        self.cast = Chromecast(cast_info, tries=1, retry_wait=0.1, timeout=2.5)
        self.socket = self.cast.socket_client
        self.receiver = self.socket.receiver_controller
        try:
            self.cast.wait(timeout=4)
            self.verified_socket = self.socket.socket
            self.require_verified_connection()
        except Exception:
            self.close()
            raise

    def close(self):
        try:
            self.cast.disconnect(timeout=1)
        except (OSError, RuntimeError):
            pass

    def require_verified_connection(self):
        if self.verified_socket is None or self.socket.socket is not self.verified_socket:
            raise CastFailure("transport-error")

    def verify_for_mutation(self):
        self.require_verified_connection()
        verify_identity(self.target)
        self.require_verified_connection()

    def read(self):
        from pychromecast.response_handler import WaitResponse

        self.require_verified_connection()
        waiting = WaitResponse(2.5, "get-status")
        self.receiver.update_status(callback_function=waiting.callback)
        waiting.wait_response()
        self.require_verified_connection()
        return parse_status(waiting.response)

    def launch(self, callback):
        self.require_verified_connection()
        # The library launch convenience method can resend a cancelled LAUNCH.
        # HomeOps makes its own retry decisions against freshly observed status.
        self.receiver.send_message({"type": "LAUNCH", "appId": CAST_APP}, callback_function=callback)

    def navigate(self, status, url):
        self.require_verified_connection()
        if self.socket.session_id != status.session or self.socket.destination_id != status.transport:
            raise CastFailure("busy")
        sent = []
        self.socket.send_message(status.transport, CAST_NAMESPACE, {
            "url": url, "force": True, "reload": False, "reload_time": 0, "sessionId": status.session,
        }, no_add_request_id=True, callback_function=lambda ok, _: sent.append(ok))
        if not sent or not sent[-1]:
            raise CastFailure("transport-error")

    def stop(self, status):
        self.require_verified_connection()
        if self.socket.session_id != status.session or self.socket.destination_id != status.transport:
            raise CastFailure("busy")
        self.receiver.send_message({"type": "STOP", "sessionId": status.session})


class CastTransport:
    def __init__(self, target, connector=CastConnection):
        self.target = target
        self.connector = connector
        self.connection = None

    def close(self):
        if self.connection is not None:
            self.connection.close()
            self.connection = None

    def execute(self, operation, launch_id, expected_session):
        from pychromecast.error import PyChromecastError, RequestTimeout

        current = UNKNOWN
        try:
            if self.connection is None:
                self.connection = self.connector(self.target)
            if operation != "status":
                self.connection.verify_for_mutation()
            current = self.connection.read()
            if current.state == "unknown":
                return "ambiguous", current
            if operation == "status":
                return "ok", current
            if operation == "launch":
                return self.launch(current, launch_id)
            return self.stop(current, expected_session)
        except CastFailure as error:
            if error.outcome != "busy":
                self.close()
            return error.outcome, UNKNOWN
        except (RequestTimeout, TimeoutError):
            self.close()
            return "timeout", UNKNOWN
        except (PyChromecastError, OSError, http.client.HTTPException):
            self.close()
            return "transport-error", UNKNOWN

    def launch(self, before, launch_id):
        if before.state != "idle":
            return "busy", before

        replies = Queue(maxsize=1)
        self.connection.launch(lambda sent, reply: replies.put_nowait((sent, reply)))
        deadline = time.monotonic() + 11
        current = before
        confirmed = None
        candidate = None
        while time.monotonic() < deadline:
            current = self.connection.read()
            try:
                sent, reply = replies.get_nowait()
            except Empty:
                pass
            else:
                if not sent or (reply is not None and parse_status(reply).state == "unknown"):
                    return "ambiguous", current
                launch_reply = parse_status(reply)
                if launch_reply.app == CAST_APP:
                    confirmed = launch_reply

            if current.state == "unknown":
                return "ambiguous", current
            if current.state == "active" and current.app != CAST_APP:
                return "busy", current
            if candidate is not None and not candidate.same_session(current):
                return "ambiguous", current
            if current.app == CAST_APP:
                if before.session == current.session or (confirmed is not None and not confirmed.same_session(current)):
                    return "ambiguous", current
                # Some receivers publish the new session without the launch request ID.
                # Require an unchanged observation of the fresh candidate before sending its URL.
                if current.dashcast and candidate is not None:
                    self.connection.navigate(current, f"{self.target.gateway}/display#{launch_id}")
                    return "ok", current
                candidate = current
            time.sleep(0.35)

        return ("timeout" if current.state == "idle" else "ambiguous"), current

    def stop(self, before, expected_session):
        if before.state == "idle":
            return "ok", before
        if before.app != CAST_APP or before.session != expected_session:
            return "busy", before
        self.connection.stop(before)
        deadline = time.monotonic() + 5
        current = before
        while time.monotonic() < deadline:
            current = self.connection.read()
            if current.state == "idle":
                return "ok", current
            if current.state == "unknown":
                return "ambiguous", current
            if not before.same_session(current):
                return "busy", current
            time.sleep(0.35)
        return "timeout", current


def unique_object(items):
    result = dict(items)
    if len(result) != len(items):
        raise ValueError("duplicate key")
    return result


def parse_request(line):
    payload = json.loads(line.decode("utf-8"), object_pairs_hook=unique_object)
    if not isinstance(payload, dict):
        raise ValueError("invalid request")
    request_id = payload.get("id")
    operation = payload.get("operation")
    launch_id = payload.get("launchId")
    session = payload.get("expectedSessionId")
    if type(request_id) is not int or not 1 <= request_id <= 2147483647:
        raise ValueError("invalid request ID")
    if payload.keys() - {"id", "operation", "launchId", "expectedSessionId"}:
        return request_id, None, None, None
    if operation == "status" and launch_id is None and session is None:
        return request_id, operation, None, None
    if operation == "launch" and matches(LAUNCH_PATTERN, launch_id) and session is None:
        return request_id, operation, launch_id, None
    if operation == "stop" and launch_id is None and matches(SESSION_PATTERN, session):
        return request_id, operation, None, session
    return request_id, None, None, None


def serve(transport, stdin, stdout):
    try:
        for line in iter(lambda: stdin.readline(MAX_FRAME + 1), b""):
            if len(line) > MAX_FRAME or not line.endswith(b"\n"):
                return 2
            try:
                request_id, operation, launch_id, session = parse_request(line)
            except (ValueError, RecursionError):
                return 2
            if operation is None:
                outcome, status = "invalid-request", UNKNOWN
            elif transport is None:
                outcome, status = "dependency-error", UNKNOWN
            else:
                outcome, status = transport.execute(operation, launch_id, session)
            reply = {"id": request_id, "outcome": outcome, "state": status.state,
                     "appId": status.app, "sessionId": status.session}
            stdout.write(json.dumps(reply, separators=(",", ":"), ensure_ascii=True).encode("ascii") + b"\n")
            stdout.flush()
            if transport is None and operation is not None:
                return 3
    finally:
        if transport is not None:
            transport.close()
    return 0


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--receiver-address", required=True)
    parser.add_argument("--receiver-id", required=True)
    parser.add_argument("--receiver-name", required=True)
    parser.add_argument("--gateway-origin", required=True)
    args = parser.parse_args()
    logging.disable(logging.CRITICAL)
    try:
        target = Target.from_args(args)
        try:
            supported = version("PyChromecast") == "14.0.10" and version("zeroconf") == "0.154.0"
            if supported:
                import pychromecast
                import zeroconf
        except (PackageNotFoundError, ImportError):
            supported = False
        return serve(CastTransport(target) if supported else None, sys.stdin.buffer, sys.stdout.buffer)
    except (ValueError, OSError):
        return 2
    except Exception:
        # Keep dependency errors and network/library tracebacks off the command channel.
        return 4


if __name__ == "__main__":
    sys.exit(main())
