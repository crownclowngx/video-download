"""Phase 0 only. stdout is a private pipe to the C# probe, never a log."""

import json
from importlib.metadata import version
import os
from pathlib import Path
import re
import sys

root = Path(os.environ["LOCALAPPDATA"]) / "Shiliu" / "tools" / "youtube-probe"
os.environ["YTDLP_NO_PLUGINS"] = "1"
sys.path.insert(0, str(root / "python"))

import yt_dlp
from yt_dlp.version import __version__


def resolve(mode, video_id):
    if (__version__, version("yt-dlp-ejs")) != ("2026.12.12", "0.9.0"):
        sys.exit(10)
    options = {
        "simulate": True, "skip_download": True, "noplaylist": True,
        "quiet": True, "no_warnings": True, "cachedir": False,
        "source_address": "0.0.0.0", "socket_timeout": 15, "extractor_retries": 1,
        "js_runtimes": {"node": {}}, "remote_components": set(),
    }
    if mode == "session":
        profile = root.parents[1] / "youtube-phase0" / "profile"
        if not (profile / "cookies.sqlite").is_file():
            sys.exit(11)
        options["cookiesfrombrowser"] = ("firefox", str(profile))
    elif mode != "guest":
        sys.exit(12)

    with yt_dlp.YoutubeDL(options) as ydl:
        if not video_id or mode == "session":
            # Only accept an explicit server-side result. A public video's success
            # or the presence of a browser database proves nothing about login.
            with ydl.urlopen("https://www.youtube.com/") as response:
                flags = set(re.findall(rb'"LOGGED_IN"\s*:\s*(true|false)', response.read(8 << 20)))
            if flags not in ({b"true"}, {b"false"}):
                sys.exit(13)
            if not video_id:
                return {"signedIn": flags == {b"true"}}
            if flags != {b"true"}:
                sys.exit(15)

        if not re.fullmatch(r"[A-Za-z0-9_-]{11}", video_id):
            sys.exit(12)
        info = ydl.extract_info("https://www.youtube.com/watch?v=" + video_id, download=False)
        if info.get("id") != video_id or info.get("live_status") not in ("not_live", "was_live"):
            sys.exit(14)
        keys = ("protocol", "url", "filesize", "width", "height", "vcodec", "acodec", "has_drm")
        formats = []
        for fmt in info.get("formats", []):
            item = {k: fmt.get(k) for k in keys}
            item["agent"] = (fmt.get("http_headers") or {}).get("User-Agent")
            formats.append(item)
        return {"duration": info["duration"], "formats": formats}


if __name__ == "__main__":
    print(json.dumps(resolve(*sys.argv[1:]), allow_nan=False))
