# Embedded with worker.py. Use the pinned IE's page and state helpers, never its
# original-file probe or the flattened list of primary and backup URLs.
def xhs_redirect(parts):
    if parts.scheme != 'https' or parts.netloc != 'www.xiaohongshu.com':
        raise Rejected('blocked')
    if parts.path.rstrip('/') == '/login':
        raise Rejected('restricted')
    if parts.path.startswith('/404'):
        raise Rejected('unavailable')
    if parts.path.startswith(('/captcha', '/website-login/captcha')):
        raise Rejected('challenge')


def xhs_extract(ie, request):
    from yt_dlp.utils import js_to_json
    import re

    page = request['page']
    identity = request['op'] == 'identity'
    if identity:
        if not request.get('session') or page != 'https://www.xiaohongshu.com/explore':
            raise Rejected('blocked')
        note_id = 'account'
    elif request['op'] == 'item' and ie.suitable(page):
        note_id = ie._match_id(page)
    else:
        raise Rejected('blocked')

    html, response = ie._download_webpage_handle(page, note_id)
    xhs_redirect(urlsplit(response.url))
    if urlsplit(response.url).path != urlsplit(page).path:
        raise Rejected('blocked')
    state = ie._search_json(r'window\.__INITIAL_STATE__\s*=', html, 'initial state',
                            note_id, transform_source=js_to_json)
    user = state.get('user') or {}
    if request.get('session'):
        if user.get('loggedIn') is False:
            raise Rejected('restricted')
        uid = (user.get('userInfo') or {}).get('userId')
        if user.get('loggedIn') is not True or not re.fullmatch('[0-9a-f]{24}', uid or ''):
            raise Rejected('unverified')
        if identity:
            return uid
        if request.get('expectedIdentity') != uid:
            raise Rejected('unverified')
    elif user.get('loggedIn') is True:
        raise Rejected('unverified')

    notes = (state.get('note') or {}).get('noteDetailMap') or {}
    note = (notes.get(note_id) or {}).get('note') or {}
    if not note or note.get('noteId', note_id) != note_id:
        raise Rejected('unavailable')
    if note.get('type') == 'normal':
        raise Rejected('not_video')
    if note.get('type') != 'video':
        raise Rejected('unsupported')
    streams = ((note.get('video') or {}).get('media') or {}).get('stream') or {}
    tracks = []
    duration = None
    for rows in streams.values():
        if not isinstance(rows, list):
            continue
        for row in rows:
            if not isinstance(row, dict) or row.get('drm') or row.get('encrypted'):
                continue
            address = row.get('masterUrl') or ''
            parts = urlsplit(address)
            if (parts.scheme not in ('https', 'http') or not re.fullmatch(r'[a-z0-9.-]+\.xhscdn\.com', parts.netloc)
                    or parts.fragment or '\\' in address or any(c.isspace() for c in address)):
                continue
            address = parts._replace(scheme='https').geturl()
            protocol = next((p for ext, p in (('.m3u8', 'm3u8_native'), ('.mpd', 'http_dash_segments'))
                             if parts.path.lower().endswith(ext)), None)
            size = row.get('size')
            if (parts.path.lower().endswith('.mp4') and row.get('format') == 'mp4'
                    and row.get('audioCodec') == 'aac' and isinstance(size, int) and size > 12):
                protocol = 'xhs_primary_mp4'
            if not protocol or (row.get('videoCodec') or '').lower() not in ('h264', 'avc', 'avc1'):
                continue
            ms = row.get('duration')
            if not isinstance(ms, (int, float)) or ms <= 0:
                continue
            if duration is None:
                duration = ms / 1000
            if abs(ms / 1000 - duration) > 0.5:
                continue
            tracks.append(dict(address=address, protocol=protocol, video='h264', bytes=size,
                               audio=row.get('audioCodec') or 'unknown', protected=False,
                               width=row.get('width'), height=row.get('height')))
    if not tracks:
        raise Rejected('unsupported')
    title = note.get('title') or note.get('desc') or note_id
    return dict(id=note_id, title=title.strip()[:150] or note_id, duration=duration,
                state='not_live', tracks=tracks)
