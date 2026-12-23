"""Offline test with the real pinned yt-dlp library and a recording HTTP handler."""
import hashlib
import contextlib
import io
import os
from pathlib import Path
import runpy
import sys
import tempfile
from email.message import Message
from unittest.mock import patch
from urllib.response import addinfourl

source = Path(__file__).resolve().parents[2] / "src/VideoDownload/Infrastructure/Extraction"
bundle = Path(os.environ["LOCALAPPDATA"]) / "Shiliu/tools/extraction/2026.12.12-ejs0.9.0"
for line in (source / "requirements.txt").read_text().splitlines():
    package, digest = line.split(" --hash=sha256:")
    file = bundle / (package.replace("-", "_").replace("==", "-") + "-py3-none-any.whl")
    assert hashlib.sha256(file.read_bytes()).hexdigest() == digest
    sys.path.insert(0, str(file))

os.environ["YTDLP_NO_PLUGINS"] = "1"
from yt_dlp import YoutubeDL
from yt_dlp.extractor.common import InfoExtractor
from yt_dlp.networking._urllib import HTTPHandler
from yt_dlp.networking.exceptions import NoSupportingHandlers

worker = runpy.run_path(str(source / "worker.py"))
assert worker["restricted"](Exception("Private video. Sign in if you've been granted access"))
assert worker["restricted"](Exception("The web client only works when logged-in"))
assert not worker["restricted"](Exception("Sign in to confirm you're not a bot"))
assert worker["challenge"](Exception("Sign in to confirm you're not a bot"))
assert not worker["restricted"](TimeoutError("timeout"))
for message, expected in (("protected by a password", "password"), ("embed-only video", "embedding"),
                          ("HTTP Error 429: Too Many Requests", "rate_limited"),
                          ("connection timed out", "network"), ("not a bot", "challenge"),
                          ("only available to team members", "team"), ("timeout", "failed")):
    assert worker["error_code"](Exception(message + " private-value")) == expected
page = "https://campus.example/lesson"
media = "https://cdn.example/audio?private-value"
requests = []


def intercept(handler, req):
    requests.append(req.full_url)
    headers = Message()
    headers["Content-Type"] = "application/json"
    response = addinfourl(io.BytesIO(b'{"title":"Lesson"}'), headers, req.full_url, 200)
    response.msg = "OK"
    return response


class CourseIE(InfoExtractor):
    _VALID_URL = r"https://campus\.example/(?P<id>lesson)"

    def _real_extract(self, url):
        item = self._download_json(url, "lesson")
        return {"id": "lesson", "title": item["title"], "formats": [
            {"url": media, "vcodec": "none", "acodec": "aac", "http_headers": {"Cookie": "forbidden"}},
            {"url": "https://cdn.example/full.mp4", "vcodec": "avc1", "acodec": "aac"},
        ]}


def monitor(event, args):
    if event == "subprocess.Popen":
        raise AssertionError("unexpected subprocess")
    if event == "socket.connect":
        raise AssertionError("unexpected connection")


sys.addaudithook(monitor)
guard = worker["guard"]((page,), "node")
budget = worker["guard"]((page,), "node")
for _ in range(96):
    budget("urllib.Request", (page,))
try:
    budget("urllib.Request", (page,))
except worker["Rejected"] as error:
    assert str(error) == "limit"
else:
    raise AssertionError("unbounded metadata requests")
direct = worker["guard"](("https://campus.example/lesson/",), "node")
for path in ("../outside", "%2e%2e/outside", "foo%5cbar", "a%00b"):
    try:
        direct("urllib.Request", (page + "/" + path,))
    except worker["Rejected"]:
        continue
    raise AssertionError("unsafe metadata path")
print("PASS bounded metadata requests and path restrictions")
local = worker["guard"]((page,), "node", local_port=12345)
local("socket.connect", (None, ("127.0.0.1", 12345)))
for endpoint in (("127.0.0.1", 12346), ("192.168.0.1", 12345)):
    try:
        local("socket.connect", (None, endpoint))
    except worker["Rejected"]:
        continue
    raise AssertionError("proxy scope too broad")
sys.addaudithook(guard)
for event, args in [
    ("socket.connect", (None, (ip, 443)))
    for ip in ("127.0.0.1", "10.0.0.2", "169.254.1.1", "::1", "fc00::1", "::ffff:127.0.0.1", "192.0.2.1")
] + [
    ("socket.connect", (None, ("8.8.8.8", 80))),
    ("urllib.Request", ("https://campus.example/lesson/redirect",)),
    ("subprocess.Popen", ("other", ["other"])),
    ("subprocess.Popen", ("node", ["node", "--permission", "-"])),
    ("urllib.Request", (page, None, {"Host": "localhost"})),
]:
    try:
        guard(event, args)
    except worker["Rejected"]:
        continue
    raise AssertionError("unexpected outbound request")
print("PASS blocked private targets, non-TLS ports, out-of-scope redirects and unapproved executables")
try:
    guard("urllib.Request", (media,))
except worker["Rejected"]:
    pass
else:
    raise AssertionError("media body must be blocked")

with tempfile.TemporaryDirectory() as work, patch.object(HTTPHandler, "https_open", intercept):
    old = os.getcwd()
    os.chdir(work)
    try:
        with YoutubeDL({"quiet": True, "cachedir": False, "proxy": ""}, auto_init=False) as ydl:
            worker["bind_session"](ydl, "campus.example", [{"name": "course", "value": "fixture", "path": "/"}])
            assert ydl.cookiejar.get_cookie_header(page) == "course=fixture"
            assert not ydl.cookiejar.get_cookie_header(media)
            assert not ydl.cookiejar.get_cookie_header("http://campus.example/lesson")
            service = worker["guard"]((page, media.partition("?")[0]), "node", "campus.example")
            for name in ("Authorization", "Cookie", "Proxy-Authorization"):
                try:
                    service("urllib.Request", (media, None, {name: "fixture"}))
                except worker["Rejected"]:
                    continue
                raise AssertionError("cross-origin credentials")
            ydl.add_info_extractor(CourseIE())
            try:
                worker["extract"](ydl, {"scope": {"extractor": "Course"}, "page": page,
                                        "op": "item", "session": [{"name": "course"}]})
            except worker["Rejected"] as error:
                assert str(error) == "unverified" and not requests
            else:
                raise AssertionError("unverified session silently used guest mode")
            result = worker["extract"](ydl, {"scope": {"extractor": "Course"}, "page": page, "op": "item"})
            assert len(result["tracks"]) == 2 and "forbidden" not in str(result) and "course=fixture" not in str(result)
        assert requests == [page] and not os.listdir(work)
    finally:
        os.chdir(old)
print("PASS one metadata request, no media requests, child processes, sidecar files or cookie headers")


def redirect(handler, req):
    requests.append(req.full_url)
    headers = Message()
    headers["Location"] = "https://127.0.0.1/forbidden"
    response = addinfourl(io.BytesIO(), headers, req.full_url, 302)
    response.msg = "Found"
    return response


requests.clear()
with contextlib.redirect_stderr(io.StringIO()), patch.object(HTTPHandler, "https_open", redirect), YoutubeDL(
        {"quiet": True, "cachedir": False, "proxy": ""}, auto_init=False) as ydl:
    try:
        ydl.urlopen(page)
    except NoSupportingHandlers as error:
        # 真实 urllib 跳转链必须经过审计，不能由网络错误替代拦截。
        assert len(error.unexpected_errors) == 1
        denied = error.unexpected_errors[0]
        assert isinstance(denied, worker["Rejected"]) and str(denied) == "blocked"
    else:
        raise AssertionError("private redirect accepted")
assert requests == [page]
print("PASS urllib redirect blocked before second HTTP handler invocation")
