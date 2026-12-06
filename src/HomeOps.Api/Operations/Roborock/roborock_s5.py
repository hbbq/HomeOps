"""Private HomeOps worker for read-only telemetry from a Roborock S5."""

import base64
import gzip
import hashlib
import io
import ipaddress
import json
import logging
import os
import re
import struct
import sys
import time
from contextlib import redirect_stderr, redirect_stdout
from pathlib import Path
from urllib.parse import urlsplit


MODEL = "roborock.vacuum.s5"
REGIONS = frozenset({"cn", "de", "us", "ru", "tw", "sg", "in", "i2"})
MAP_PATH = "/home/getmapfileurl"
MAX_REQUEST = 4096
MAX_MAP_DOWNLOAD = 2 * 1024 * 1024
MAX_MAP_PAYLOAD = 4 * 1024 * 1024
MAX_PNG = 512 * 1024
MAX_PNG_SIDE = 1024


class OperationError(Exception):
    def __init__(self, code, retry_after=None):
        self.code = code
        self.retry_after = retry_after


def load_secret(name):
    import win32crypt

    try:
        path = Path(os.environ["LOCALAPPDATA"]) / "RoborockS5-Phase1" / f"{name}.dpapi"
        with path.open("rb") as file:
            encrypted = file.read(16 * 1024 + 1)
        if len(encrypted) > 16 * 1024:
            raise ValueError
        _, plaintext = win32crypt.CryptUnprotectData(encrypted, None, None, None, 1)
        secret = json.loads(plaintext)
        if not isinstance(secret, dict):
            raise ValueError
        return secret
    except Exception:
        raise OperationError(f"{name}_credentials_unavailable") from None


def open_device():
    from miio import RoborockVacuum

    class ReadOnlyVacuum(RoborockVacuum):
        timeout = 0.9
        retry_count = 1

        def send(self, command, parameters=None, retry_count=None, *, extra_parameters=None):
            if command not in {"get_status", "get_map_v1"}:
                raise OperationError("invalid_operation")
            if command == "get_map_v1":
                retry_count = 0
            return super().send(command, parameters, retry_count, extra_parameters=extra_parameters)

    secret = load_secret("device")
    try:
        host = str(ipaddress.IPv4Address(secret["host"]))
        token = secret["token"]
        if not re.fullmatch(r"[a-fA-F0-9]{32}", token):
            raise ValueError
    except (KeyError, TypeError, ValueError):
        raise OperationError("device_credentials_unavailable") from None
    return ReadOnlyVacuum(host, token, model=MODEL)


def normalize_status(status):
    data = status.data
    error_code = status.error_code if data.get("error_code") is not None else None
    return {
        "stateCode": status.state_code,
        "batteryPercent": status.battery,
        "cleaningSeconds": int(status.clean_time.total_seconds()),
        "cleanedAreaM2": status.clean_area,
        "fanPowerCode": status.fanspeed if data.get("fan_power") is not None else None,
        "inCleaningCode": int(data["in_cleaning"]) if data.get("in_cleaning") is not None else None,
        "errorCode": error_code,
        "error": status.error if error_code else None,
    }


def valid_reference(value):
    return (
        isinstance(value, str)
        and 0 < len(value) <= 1024
        and value != "retry"
        and value.isascii()
        and value.isprintable()
    )


# Xiaomi's request format follows Xiaomi Cloud Map Extractor by Piotr Machowski
# (MIT, see tools/RoborockS5/LICENSE.xiaomi-cloud-map-extractor).
def signed_map_request(reference, encoded_secret):
    from Crypto.Cipher import ARC4

    nonce = os.urandom(8) + int(time.time() // 60).to_bytes(4, "big")
    key = hashlib.sha256(base64.b64decode(encoded_secret, validate=True) + nonce).digest()
    signed_nonce = base64.b64encode(key).decode("ascii")

    def sign(fields):
        pairs = [f"{name}={value}" for name, value in fields.items()]
        content = "&".join(["POST", MAP_PATH, *pairs, signed_nonce])
        return base64.b64encode(hashlib.sha1(content.encode()).digest()).decode("ascii")

    fields = {"data": json.dumps({"obj_name": reference}, separators=(",", ":"))}
    fields["rc4_hash__"] = sign(fields)
    encrypted = {
        name: base64.b64encode(ARC4.new(key, drop=1024).encrypt(value.encode())).decode("ascii")
        for name, value in fields.items()
    }
    encrypted["signature"] = sign(encrypted)
    encrypted["ssecurity"] = encoded_secret
    encrypted["_nonce"] = base64.b64encode(nonce).decode("ascii")
    return encrypted, key


def read_http_body(response, max_size, deadline):
    body = bytearray()
    for chunk in response.iter_content(chunk_size=32 * 1024):
        body.extend(chunk)
        if len(body) > max_size or time.monotonic() > deadline:
            raise OperationError("cloud_response_limit")
    return bytes(body)


def check_http_status(response, *, lookup=False):
    if response.status_code == 429:
        retry_after = response.headers.get("Retry-After", "")
        seconds = 60
        if retry_after.isascii() and retry_after.isdecimal() and len(retry_after) < 8:
            seconds = int(retry_after)
        raise OperationError("cloud_rate_limited", max(1, min(3600, seconds)))
    if lookup and response.status_code in {401, 403}:
        raise OperationError("cloud_auth_required")
    if response.status_code != 200:
        raise OperationError("cloud_unavailable")


def valid_download_url(url):
    if not isinstance(url, str) or not 1 <= len(url) <= 8192:
        return False
    if not url.isascii() or not url.isprintable() or "\\" in url:
        return False
    try:
        target = urlsplit(url)
        host = target.hostname or ""
        return (
            target.scheme == "https"
            and target.netloc.lower() in (host, host + ":443")
            and not target.fragment
            and re.fullmatch(r"[a-z0-9.-]+", host) is not None
            and host.endswith((".mi.com", ".xiaomi.com"))
        )
    except ValueError:
        return False


def map_url(reference, session, deadline):
    from Crypto.Cipher import ARC4

    secret = load_secret("cloud")
    try:
        region = secret["region"]
        token = secret["service"]
        agent = secret["agent"]
        user = str(secret["user"])
        if region not in REGIONS or not user.isdecimal() or not token or not agent:
            raise ValueError
        fields, key = signed_map_request(reference, secret["security"])
    except (KeyError, TypeError, ValueError):
        raise OperationError("cloud_credentials_unavailable") from None

    prefix = "" if region == "cn" else region + "."
    endpoint = f"https://{prefix}api.io.mi.com/app{MAP_PATH}"
    headers = {
        "Accept-Encoding": "identity",
        "User-Agent": agent,
        "Content-Type": "application/x-www-form-urlencoded",
        "x-xiaomi-protocal-flag-cli": "PROTOCAL-HTTP2",
        "MIOT-ENCRYPT-ALGORITHM": "ENCRYPT-RC4",
    }
    cookies = {
        "userId": user,
        "yetAnotherServiceToken": token,
        "serviceToken": token,
        "locale": "en_GB",
        "timezone": "GMT+02:00",
        "is_daylight": "1",
        "dst_offset": "3600000",
        "channel": "MI_APP_STORE",
    }
    with session.post(endpoint, headers=headers, cookies=cookies, params=fields, stream=True,
                      allow_redirects=False, timeout=(3, 5)) as response:
        check_http_status(response, lookup=True)
        payload = read_http_body(response, 64 * 1024, deadline)
    try:
        decoded = base64.b64decode(payload.strip(), validate=True)
        response_data = json.loads(ARC4.new(key, drop=1024).decrypt(decoded))
        url = (response_data.get("result") or {}).get("url")
    except (AttributeError, TypeError, ValueError):
        raise OperationError("cloud_response_invalid") from None

    if not url:
        raise OperationError("map_unavailable")
    if not valid_download_url(url):
        raise OperationError("cloud_map_url_invalid")
    return url


def download_map(reference):
    import requests

    deadline = time.monotonic() + 15
    try:
        with requests.Session() as lookup:
            lookup.trust_env = False
            url = map_url(reference, lookup, deadline)
        # A separate session keeps Xiaomi account cookies off the map storage request.
        with requests.Session() as download:
            download.trust_env = False
            with download.get(url, headers={"Accept-Encoding": "identity"}, stream=True,
                              allow_redirects=False, timeout=(3, 5)) as response:
                check_http_status(response)
                return read_http_body(response, MAX_MAP_DOWNLOAD, deadline)
    except requests.RequestException:
        raise OperationError("cloud_unavailable") from None


def unpack_map(compressed):
    with gzip.GzipFile(fileobj=io.BytesIO(compressed)) as stream:
        data = stream.read(MAX_MAP_PAYLOAD + 1)
    if len(data) > MAX_MAP_PAYLOAD or len(data) < 20 or data[:2] != b"rr":
        raise ValueError

    # Validate block lengths and image dimensions before the parser allocates the canvas.
    offset, = struct.unpack_from("<H", data, 2)
    if not 20 <= offset <= len(data):
        raise ValueError
    while offset < len(data):
        kind, header_length, payload_length = struct.unpack_from("<HHI", data, offset)
        end = offset + header_length + payload_length
        if not 8 <= header_length <= 255 or end > len(data):
            raise ValueError
        if kind == 2:
            if header_length < 24:
                raise ValueError
            height, width = struct.unpack_from("<II", data, offset + header_length - 8)
            if not (1 <= width <= 1024 and 1 <= height <= 1024 and width * height <= payload_length):
                raise ValueError
        offset = end
    return data


def render_map(compressed):
    from PIL import Image, ImageDraw, ImageOps
    from vacuum_map_parser_base.config.color import ColorsPalette, SupportedColor
    from vacuum_map_parser_base.config.drawable import Drawable
    from vacuum_map_parser_base.config.image_config import ImageConfig
    from vacuum_map_parser_base.config.size import Sizes
    from vacuum_map_parser_roborock.map_data_parser import RoborockMapDataParser

    palette = ColorsPalette({SupportedColor.MAP_OUTSIDE: (0, 0, 0, 0)})
    layers = [Drawable.PATH, Drawable.CHARGER, Drawable.CLEANED_AREA, Drawable.NO_GO_AREAS,
              Drawable.NO_MOPPING_AREAS, Drawable.VIRTUAL_WALLS, Drawable.ZONES]
    parser = RoborockMapDataParser(palette, Sizes(), layers, ImageConfig(scale=2), [])
    try:
        parsed = parser.parse(unpack_map(compressed))
        if parsed.image is None or parsed.image.is_empty:
            raise ValueError
        image = parsed.image.data
        robot = parsed.vacuum_position
        if robot is not None and robot.a is not None:
            parser._image_generator._draw_vacuum_position(parsed)
        elif robot is not None:
            point = robot.to_img(parsed.image.dimensions)
            radius = 5
            ImageDraw.Draw(image).ellipse(
                (point.x - radius, point.y - radius, point.x + radius, point.y + radius),
                fill="white", outline="black",
            )
        bounds = image.getchannel("A").getbbox()
        if bounds is None:
            raise ValueError
        image = ImageOps.expand(image.crop(bounds), border=8, fill=(0, 0, 0, 0))
        image.thumbnail((MAX_PNG_SIDE, MAX_PNG_SIDE), Image.Resampling.LANCZOS)
        output = io.BytesIO()
        image.save(output, format="PNG", optimize=True)
        while output.tell() > MAX_PNG and max(image.size) > 256:
            side = max(image.size) * 3 // 4
            image.thumbnail((side, side), Image.Resampling.LANCZOS)
            output.seek(0)
            output.truncate()
            image.save(output, format="PNG", optimize=True)
        if output.tell() > MAX_PNG:
            raise ValueError
        return base64.b64encode(output.getvalue()).decode("ascii")
    except Exception:
        raise OperationError("map_decode_failed") from None


class Worker:
    def __init__(self):
        self.vacuum = None

    def handle(self, request):
        if not isinstance(request, dict):
            raise OperationError("invalid_request")
        operation = request.get("operation")
        if operation == "map" and request.keys() == {"operation", "reference"}:
            reference = request["reference"]
            if not valid_reference(reference):
                raise OperationError("invalid_request")
            return {"mapPng": render_map(download_map(reference))}

        if operation not in ("status", "mapReference") or request.keys() - {"operation", "reference"}:
            raise OperationError("invalid_request")
        if request.get("reference") is not None:
            raise OperationError("invalid_request")
        if self.vacuum is None:
            self.vacuum = open_device()
        try:
            if operation == "status":
                return {"status": normalize_status(self.vacuum.status())}
            result = self.vacuum.map()
        except Exception:
            raise OperationError("lan_unavailable") from None
        if not isinstance(result, list) or not result or not valid_reference(result[0]):
            raise OperationError("map_unavailable")
        return {"reference": result[0]}


def main():
    logging.disable(logging.CRITICAL)
    worker = Worker()
    protocol_output = sys.stdout
    stdin = sys.stdin.buffer
    with open(os.devnull, "w") as quiet, redirect_stdout(quiet), redirect_stderr(quiet):
        while line := stdin.readline(MAX_REQUEST + 1):
            try:
                if len(line) > MAX_REQUEST:
                    while line and not line.endswith(b"\n"):
                        line = stdin.readline(MAX_REQUEST + 1)
                    raise OperationError("invalid_request")
                reply = worker.handle(json.loads(line))
                encoded = json.dumps(reply, separators=(",", ":"), allow_nan=False)
            except OperationError as error:
                reply = {"error": error.code}
                if error.retry_after is not None:
                    reply["retryAfterSeconds"] = error.retry_after
                encoded = json.dumps(reply, separators=(",", ":"))
            except (RecursionError, UnicodeError, json.JSONDecodeError):
                encoded = '{"error":"invalid_request"}'
            except ImportError:
                encoded = '{"error":"dependency_unavailable"}'
            except Exception:
                encoded = '{"error":"worker_failed"}'
            print(encoded, file=protocol_output, flush=True)


if __name__ == "__main__":
    main()
