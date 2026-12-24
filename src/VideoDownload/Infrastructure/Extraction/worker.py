"""Isolated metadata worker. The sole stdout message goes to the host pipe."""
import contextlib
import itertools
import ipaddress
import json
import os
import subprocess
import sys
from http.cookiejar import Cookie
from urllib.parse import unquote, urlsplit


class Rejected(Exception):
    pass


def guard(prefixes, node, origin=None, local_port=None, scripts=False, check_path=None):
    # The pinned stdlib urllib backend emits this event again for redirects.
    # This is a dedicated-provider restriction, not a general network sandbox.
    remaining = {"urllib.Request": 96, "socket.connect": 128, "subprocess.Popen": 8}
    def audit(event, args):
        if event in remaining:
            remaining[event] -= 1
            if remaining[event] < 0:
                raise Rejected("limit")
        if event == "urllib.Request":
            url = args[0]
            parts = urlsplit(url)
            headers = {key.lower() for key in args[2]} if len(args) > 2 else set()
            if ("proxy-authorization" in headers or "host" in headers
                    or (not origin or parts.netloc != origin) and headers.intersection(
                        ("cookie", "authorization", "referer"))):
                raise Rejected("blocked")
            decoded = unquote(parts.path)
            if (len(url) > 16384 or parts.username is not None or parts.fragment or "\\" in decoded
                    or any(segment in (".", "..") for segment in decoded.split("/"))
                    or any(ord(char) < 32 for char in decoded)):
                raise Rejected("blocked")
            path = parts._replace(query="", fragment="").geturl()
            if check_path:
                check_path(parts)
            if parts.scheme != "https" or not any(
                    path.startswith(p) if p.endswith("/") else path == p for p in prefixes):
                raise Rejected("blocked")
        elif event == "socket.connect":
            endpoint = args[1]
            if local_port and endpoint == ("127.0.0.1", local_port):
                return
            if not isinstance(endpoint, tuple) or len(endpoint) < 2 or endpoint[1] != 443:
                raise Rejected("blocked")
            try:
                ip = ipaddress.ip_address(endpoint[0])
            except ValueError:
                raise Rejected("blocked") from None
            if (not ip.is_global or ip.is_multicast or ip.is_reserved or getattr(ip, "ipv4_mapped", None)
                    or ip.version == 6 and (ip.packed[0] & 0xe0 != 0x20 or getattr(ip, "scope_id", None))):
                raise Rejected("blocked")
        elif event == "subprocess.Popen":
            # On Windows the executable may be None and args[1] is a command line.
            commands = [[node, "--version"], [node, "--permission", "-"]]
            if not scripts or args[0] not in (None, node) or not any(
                    args[1] == cmd or args[1] == subprocess.list2cmdline(cmd) for cmd in commands):
                raise Rejected("blocked")
    return audit


def extract(ydl, request):
    op = request["op"]
    scope = request["scope"]
    key = scope["extractor"]
    extractor = ydl.get_info_extractor(key)
    if key == "XiaoHongShu":
        return xhs_extract(extractor, request)
    if op == "identity":
        raise Rejected("blocked")
    # 网站复验之外，确认提取器也识别了所授身份，避免静默按访客解析。
    if request.get("session") and getattr(extractor, "is_authenticated", False) is not True:
        raise Rejected("unverified")
    # Do not follow lazy entries or execute download/post-processing selection.
    info = ydl.extract_info(request["page"], download=False, process=False, ie_key=key)
    if not info:
        raise Rejected("unsupported")
    if op == "page":
        offset, count = request["offset"], request["count"]
        if not 0 <= offset <= 10000 or not 1 <= count <= 100:
            raise Rejected("limit")
        if info.get("_type") != "playlist":
            raise Rejected("unsupported")
        rows = list(itertools.islice(info["entries"], offset, offset + count + 1))
        return {
            "title": info.get("title"),
            "items": [{"id": item["id"], "title": item.get("title")} for item in rows[:count]],
            "next": offset + count if len(rows) > count else None,
        }
    if info.get("_type", "video") != "video":
        raise Rejected("unsupported")
    tracks = []
    for fmt in info.get("formats") or ():
        address = fmt.get("url") or ""
        if not address.startswith("https://") or fmt.get("protocol") == "mhtml":
            continue
        if len(tracks) >= 512:
            raise Rejected("limit")
        tracks.append({
            "address": address,
            "manifestAddress": fmt.get("manifest_url") if (fmt.get("manifest_url") or "").startswith("https://") else None,
            "protocol": fmt.get("protocol") or "https",
            "video": fmt.get("vcodec") or "unknown",
            "audio": fmt.get("acodec") or "unknown",
            "protected": bool(info.get("has_drm") or fmt.get("has_drm")),
            "language": fmt.get("language"),
            "width": fmt.get("width"), "height": fmt.get("height"),
            "fps": fmt.get("fps"), "bytes": fmt.get("filesize"),
            "userAgent": (fmt.get("http_headers") or {}).get("User-Agent") or ydl.params["http_headers"].get("User-Agent"),
        })
    return {"id": info["id"], "title": info["title"], "duration": info.get("duration"),
            "state": info.get("live_status") or ("is_live" if info.get("is_live") else "unknown"),
            "tracks": tracks}


def challenge(error):
    text = str(error).casefold()
    return "not a bot" in text or "captcha" in text


def restricted(error):
    # 只上报明确的身份/权益挑战，不把网络、限流或人机验证误判成登录。
    text = str(error).casefold()
    if challenge(error):
        return False
    return any(s in text for s in (
        "private video", "this video is private", "sign in if you've been granted access",
        "sign in to confirm your age", "sign in to view this video",
        "only available to members", "members-only content", "join this channel to get access",
        "only available to premium", "requires authentication", "only works when logged-in"))


def error_code(error):
    text = str(error).casefold()
    if challenge(error):
        return "challenge"
    if "http error 429" in text or "too many requests" in text or "rate limit exceeded" in text:
        return "rate_limited"
    if any(s in text for s in ("timed out", "connection reset", "temporary failure in name resolution")):
        return "network"
    if "protected by a password" in text or "video password" in text:
        return "password"
    if "embed-only video" in text or "cannot be played here" in text:
        return "embedding"
    if "only available to team members" in text or "team access required" in text:
        return "team"
    return "restricted" if restricted(error) else "failed"


def bind_session(ydl, origin, entries):
    # 站点显式授权的单次请求。仅限目标 HTTPS 主机，不读取任何本地浏览器文件。
    for row in entries:
        ydl.cookiejar.set_cookie(Cookie(
            0, row["name"], row["value"], None, False, origin, False, False,
            row["path"], True, True, None, True, None, None, {}))


def run(request):
    if request.get("version") != 1 or request.get("op") not in ("probe", "page", "item", "identity"):
        raise Rejected("version")
    node, *wheels = sys.argv[1:]
    sys.path[:0] = wheels
    from yt_dlp import YoutubeDL
    from yt_dlp.version import __version__
    from yt_dlp_ejs import version
    runtime = subprocess.check_output([node, "--version"], timeout=5, text=True).strip()
    if sys.version_info[:2] != (3, 13) or not runtime.startswith("v24."):
        raise Rejected("version")
    resolver = ".".join(str(int(v)) for v in __version__.split("."))
    if [os.path.basename(p) for p in wheels] != [
            f"yt_dlp-{resolver}-py3-none-any.whl", f"yt_dlp_ejs-{version}-py3-none-any.whl"]:
        raise Rejected("version")
    if request["op"] == "probe":
        # Exercise the extractor registry and conversion without network or credentials.
        with YoutubeDL({"quiet": True, "cachedir": False}, auto_init=False) as ydl:
            for key in ("Youtube", "Vimeo", "XiaoHongShu"):
                if not ydl.get_info_extractor(key):
                    raise Rejected("version")
            ydl.extract_info = lambda *a, **k: {"id": "sample", "title": "Sample", "formats": [
                {"url": "https://example.org/v", "vcodec": "avc1", "acodec": "none"}]}
            sample = extract(ydl, {"op": "item", "scope": {"extractor": "Youtube"}, "page": "https://example.org/"})
            if sample["tracks"][0]["video"] != "avc1":
                raise Rejected("version")
        return {"resolver": resolver, "scripts": version, "node": runtime, "python": sys.version.split()[0]}

    prefixes = tuple(request["scope"]["metadataPrefixes"])
    origin = urlsplit(request["page"]).hostname
    port = request.get("localPort")
    if port is not None and (type(port) is not int or not 1 <= port <= 65535):
        raise Rejected("blocked")
    scripts = request["scope"].get("allowScriptRuntime") is True
    # urllib errors can be wrapped by yt-dlp's request director. Remember only
    # the local classification, never the redirect URL or upstream error text.
    rejection = None
    def classify(parts):
        nonlocal rejection
        try:
            xhs_redirect(parts)
        except Rejected as error:
            rejection = str(error)
            raise
    check = classify if request["scope"]["extractor"] == "XiaoHongShu" else None
    sys.addaudithook(guard(prefixes, node, origin, port, scripts, check))
    with YoutubeDL({
        "simulate": True, "skip_download": True, "check_formats": False,
        "noplaylist": request["op"] == "item", "extract_flat": True,
        "quiet": True, "no_warnings": True, "cachedir": False,
        "proxy": f"http://127.0.0.1:{port}" if port else "",
        "source_address": "0.0.0.0", "socket_timeout": 12, "extractor_retries": 0,
        "js_runtimes": {"node": {"path": node}} if scripts else {}, "remote_components": set(),
    }, auto_init=False) as ydl:
        bind_session(ydl, origin, request.get("session", ()))
        from yt_dlp.utils import DownloadError, ExtractorError
        try:
            return extract(ydl, request)
        except (DownloadError, ExtractorError) as error:
            raise Rejected(rejection or error_code(error)) from None
        except Exception:
            if rejection:
                raise Rejected(rejection) from None
            raise


def main():
    request = json.load(sys.stdin.buffer)
    response = {"version": 1, "op": request.get("op")}
    try:
        with contextlib.redirect_stdout(sys.stderr):
            response["data"] = run(request)
    except Rejected as error:
        response["error"] = str(error)
    except Exception:
        # Never serialize upstream exception text, URLs, cookies or full metadata.
        response["error"] = "failed"
    print(json.dumps(response, allow_nan=False))


if __name__ == "__main__":
    main()
