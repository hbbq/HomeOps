import io
import json
from types import SimpleNamespace
import unittest
from unittest.mock import Mock, patch
from uuid import UUID

from cast_helper import (
    BACKDROP_APP, CAST_APP, CAST_NAMESPACE, CAST_PORT, CAST_SERVICE, IDLE, MAX_FRAME, UNKNOWN,
    CastConnection, CastFailure, CastTransport, Status, Target, parse_status,
    discover, serve, verify_identity,
)


TARGET = Target("192.168.10.3", UUID("29254aba-af6a-4d61-90d8-6cc6f52b44d1"),
                "Office", "http://192.168.10.2:54119", "192.168.10.2")
LAUNCH_ID = "a" * 32
DASHCAST = Status("active", CAST_APP, "owned", "transport-owned", True)
USER_DASHCAST = Status("active", CAST_APP, "user", "transport-user", True)
OTHER = Status("active", "1234ABCD", "other", "transport-other")


def receiver_status(app, session, transport, namespaces=None):
    return {"type": "RECEIVER_STATUS", "status": {"applications": [{
        "appId": app, "sessionId": session, "transportId": transport,
        "namespaces": namespaces or [],
    }]}}


class CastTransportTests(unittest.TestCase):
    def setUp(self):
        delay = patch("cast_helper.time.sleep")
        delay.start()
        self.addCleanup(delay.stop)
        self.wire = Mock()
        self.connect = Mock(return_value=self.wire)
        self.transport = CastTransport(TARGET, self.connect)

    def test_strict_idle_and_active_shapes(self):
        self.assertEqual(parse_status({"type": "RECEIVER_STATUS", "status": {"volume": {}}}), IDLE)
        self.assertEqual(parse_status({"type": "RECEIVER_STATUS", "status": {"applications": []}}), IDLE)
        self.assertEqual(parse_status(receiver_status(BACKDROP_APP, "a", "b")).state, "idle")
        self.assertEqual(parse_status(receiver_status(CAST_APP, "owned", "transport-owned",
                                                      [{"name": CAST_NAMESPACE}])), DASHCAST)

        for malformed in (
            None, {"type": "LAUNCH_ERROR", "status": {"applications": []}},
            {"type": "RECEIVER_STATUS", "status": {}},
            {"type": "RECEIVER_STATUS", "status": {"applications": None, "volume": {}}},
            {"type": "RECEIVER_STATUS", "status": {"applications": [{}]}},
            receiver_status(BACKDROP_APP, None, "t"),
        ):
            with self.subTest(malformed=malformed):
                self.assertEqual(parse_status(malformed), UNKNOWN)

    def test_unrelated_or_ambiguous_receiver_gets_no_launch(self):
        for state, result in ((OTHER, "busy"), (USER_DASHCAST, "busy"), (UNKNOWN, "ambiguous")):
            with self.subTest(state=state):
                self.wire.read.return_value = state
                self.assertEqual(self.transport.execute("launch", LAUNCH_ID, None), (result, state))
        self.wire.launch.assert_not_called()
        self.wire.navigate.assert_not_called()
        self.wire.stop.assert_not_called()

    def test_launch_can_observe_new_session_when_success_reply_is_omitted(self):
        self.wire.read.side_effect = [IDLE, IDLE, DASHCAST, DASHCAST]
        self.assertEqual(self.transport.execute("launch", LAUNCH_ID, None), ("ok", DASHCAST))
        self.wire.verify_for_mutation.assert_called_once()
        self.wire.launch.assert_called_once()
        self.wire.navigate.assert_called_once_with(DASHCAST, f"{TARGET.gateway}/display#{LAUNCH_ID}")

    def test_launch_mismatch_between_candidate_and_own_reply_is_ambiguous(self):
        self.wire.read.side_effect = [IDLE, USER_DASHCAST]
        self.wire.launch.side_effect = lambda callback: callback(True, receiver_status(
            CAST_APP, "owned", "transport-owned", [{"name": CAST_NAMESPACE}]))
        self.assertEqual(self.transport.execute("launch", LAUNCH_ID, None), ("ambiguous", USER_DASHCAST))
        self.wire.navigate.assert_not_called()

    def test_changed_candidate_and_concurrent_other_app_receive_no_url(self):
        self.wire.read.side_effect = [IDLE, DASHCAST, USER_DASHCAST]
        self.assertEqual(self.transport.execute("launch", LAUNCH_ID, None), ("ambiguous", USER_DASHCAST))
        self.wire.read.side_effect = [IDLE, OTHER]
        self.assertEqual(self.transport.execute("launch", LAUNCH_ID, None), ("busy", OTHER))
        self.wire.navigate.assert_not_called()
        self.wire.stop.assert_not_called()

    def test_stop_checks_current_exact_app_and_session_and_confirms_idle(self):
        self.wire.read.side_effect = [USER_DASHCAST, OTHER, DASHCAST, IDLE]
        self.assertEqual(self.transport.execute("stop", None, "owned"), ("busy", USER_DASHCAST))
        self.assertEqual(self.transport.execute("stop", None, "owned"), ("busy", OTHER))
        self.assertEqual(self.transport.execute("stop", None, "owned"), ("ok", IDLE))
        self.wire.stop.assert_called_once_with(DASHCAST)
        self.wire.launch.assert_not_called()

    def test_mutation_requires_fresh_identity_verification(self):
        self.wire.verify_for_mutation.side_effect = CastFailure("identity-mismatch")
        self.assertEqual(self.transport.execute("launch", LAUNCH_ID, None), ("identity-mismatch", UNKNOWN))
        self.wire.read.assert_not_called()
        self.wire.launch.assert_not_called()

    def test_connection_failure_discards_connection_before_reconnecting(self):
        self.wire.read.side_effect = TimeoutError
        self.assertEqual(self.transport.execute("status", None, None), ("timeout", UNKNOWN))
        self.wire.close.assert_called_once()
        self.wire.read.side_effect = None
        self.wire.read.return_value = IDLE
        self.assertEqual(self.transport.execute("status", None, None), ("ok", IDLE))
        self.assertEqual(self.connect.call_count, 2)

    def test_changed_connected_socket_refuses_command(self):
        connection = CastConnection.__new__(CastConnection)
        connection.verified_socket = object()
        connection.socket = SimpleNamespace(socket=object())
        connection.receiver = Mock()
        with self.assertRaisesRegex(CastFailure, "transport-error"):
            connection.stop(DASHCAST)
        connection.receiver.send_message.assert_not_called()


class ProtocolTests(unittest.TestCase):
    def test_explicit_origin_has_no_path_query_or_redirect(self):
        args = SimpleNamespace(receiver_address=TARGET.receiver, receiver_name=TARGET.name,
                               receiver_id=str(TARGET.identity), gateway_origin=TARGET.gateway)
        self.assertEqual(Target.from_args(args), TARGET)
        for suffix in ("/", "?url=x", "#x", "/other"):
            with self.subTest(suffix=suffix), self.assertRaises(ValueError):
                args.gateway_origin = TARGET.gateway + suffix
                Target.from_args(args)

    def test_typed_replies_and_ordered_disconnect(self):
        requests = io.BytesIO(
            b'{"id":1,"operation":"status","launchId":null,"expectedSessionId":null}\n'
            b'{"id":2,"operation":"launch","url":"https://other.invalid"}\n'
        )
        output = io.BytesIO()
        transport = Mock()
        transport.execute.return_value = ("ok", IDLE)
        self.assertEqual(serve(transport, requests, output), 0)
        self.assertEqual([json.loads(line) for line in output.getvalue().splitlines()], [
            {"id": 1, "state": "idle", "outcome": "ok", "appId": None, "sessionId": None},
            {"id": 2, "state": "unknown", "outcome": "invalid-request", "appId": None, "sessionId": None},
        ])
        transport.execute.assert_called_once_with("status", None, None)
        transport.close.assert_called_once()

    def test_bad_framing_has_no_output_or_side_effects(self):
        for wire in (b"\x00" * (MAX_FRAME + 1), b'{"id":1,"id":2,"operation":"status"}\n', b'{"id":1}'):
            with self.subTest(wire=wire):
                transport, output = Mock(), io.BytesIO()
                self.assertEqual(serve(transport, io.BytesIO(wire), output), 2)
                self.assertEqual(output.getvalue(), b"")
                transport.execute.assert_not_called()
                transport.close.assert_called_once()

    def test_dependency_failure_has_typed_outcome(self):
        output = io.BytesIO()
        self.assertEqual(serve(None, io.BytesIO(b'{"id":1,"operation":"status"}\n'), output), 3)
        self.assertEqual(json.loads(output.getvalue())["outcome"], "dependency-error")

    @patch("zeroconf.ServiceBrowser")
    @patch("zeroconf.Zeroconf")
    def test_discovery_demands_configured_ipv4_peer_and_cast_port(self, zeroconf, browser):
        from zeroconf import IPVersion, ServiceStateChange

        info = zeroconf.return_value.get_service_info.return_value
        info.properties = {b"id": TARGET.identity.hex.encode()}
        info.port = CAST_PORT
        info.parsed_addresses.return_value = [TARGET.receiver]
        browser.side_effect = lambda zc, kind, handlers: (
            handlers[0](zc, CAST_SERVICE, "configured._googlecast._tcp.local.", ServiceStateChange.Added)
            or Mock()
        )

        discover(TARGET)
        zeroconf.assert_called_once_with(interfaces=[TARGET.interface], ip_version=IPVersion.V4Only)
        info.parsed_addresses.return_value = ["192.168.10.4"]
        with self.assertRaisesRegex(CastFailure, "peer-mismatch"):
            discover(TARGET)
        info.parsed_addresses.return_value = [TARGET.receiver]
        info.port = CAST_PORT + 1
        with self.assertRaisesRegex(CastFailure, "peer-mismatch"):
            discover(TARGET)

    @patch("cast_helper.http.client.HTTPSConnection")
    def test_local_identity_uses_fixed_https_endpoint_and_rejects_mismatch(self, factory):
        conn = factory.return_value
        response = conn.getresponse.return_value
        response.status = 200
        response.read.return_value = json.dumps({
            "device_info": {"name": TARGET.name, "ssdp_udn": str(TARGET.identity), "model_name": "Chromecast"},
        }).encode()
        self.assertEqual(verify_identity(TARGET), "Chromecast")
        conn.request.assert_called_once_with("GET", "/setup/eureka_info?params=device_info,name")
        conn.close.assert_called_once()

        response.read.return_value = b'{"device_info":{"name":"Office","ssdp_udn":"non-matching"}}'
        with self.assertRaisesRegex(CastFailure, "identity-mismatch"):
            verify_identity(TARGET)

        response.status = 302
        with self.assertRaisesRegex(CastFailure, "identity-mismatch"):
            verify_identity(TARGET)


if __name__ == "__main__":
    unittest.main()
