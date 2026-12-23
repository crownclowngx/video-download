"""Incremental PIRSA course catalogue update. Python 3.10+, standard library."""
import argparse
import hashlib
import html
import json
import os
import re
import sys
import tempfile
import time
from concurrent.futures import ThreadPoolExecutor
from datetime import date, datetime
from pathlib import Path
from urllib.error import HTTPError, URLError
from urllib.parse import unquote, urlsplit
from urllib.request import Request, urlopen

BASE = 'https://pirsa.org'
INDEX = '/search-collections?collection_type%5B0%5D=30'
LIMIT = 8 * 1024 * 1024


def check(ok, message):
    if not ok:
        raise ValueError(message)


def fetch(path):
    req = Request(BASE + path, headers={
        'User-Agent': 'Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 '
                      '(KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36',
        'Accept-Language': 'en'})
    for attempt in range(3):
        try:
            time.sleep(0.25)
            with urlopen(req, timeout=30) as resp:
                check(resp.url == req.full_url and resp.status == 200, f'页面异常 {path}')
                return resp.read().decode('utf-8')
        except (URLError, TimeoutError, ConnectionError) as exc:
            if attempt == 2 or (isinstance(exc, HTTPError) and exc.code < 500 and exc.code != 429):
                raise
            time.sleep(3 * (attempt + 1))


def plain(value):
    return ' '.join(html.unescape(re.sub(r'<[^>]+>', ' ', value)).split())


def field(pattern, text, label):
    match = re.search(pattern, text, re.S)
    check(match, f'无法识别{label}，请核查官网页面')
    return plain(match[1])


def number(text):
    return int(text.replace(',', ''))


def cards(page):
    data = fetch(INDEX + (f'&page=%2C{page}' if page else ''))
    bounds = re.search(r'([\d,]+) - ([\d,]+) of ([\d,]+)', data)
    check(bounds, f'目录第 {page + 1} 页缺少分页信息')
    start, end, total = map(number, bounds.groups())
    result = {}
    for card in re.findall(r'<article\b.*?</article>', data, re.S):
        code = field(r'href="/(c[0-9]{5})"', card, '课程编号').upper()
        year = int(field(r'<time datetime="([0-9]{4})-', card, code))
        count = number(field(r'<span class="tag">\s*([\d,]+)\s*talks?\s*</span>', card, code))
        # The site repeats the cards in two layouts.
        check(result.setdefault(code, (year, count)) == (year, count), f'{code} 目录冲突')
    check(start == 12 * page + 1 and len(result) == end - start + 1, f'目录分页不完整 {page}')
    return total, result


def detail(entry):
    code, (year, count) = entry
    path = '/' + code.lower()
    first = fetch(path)
    header = first.split('data-display="results--cards"', 1)[0]
    check(field(r'<span class="number tag">(.*?)</span>', header, code).upper() == code,
          f'{code} 课程编号不一致')
    check(int(field(r'<time datetime="([0-9]{4})-', header, code)) == year, f'{code} 年份不一致')
    check(number(field(r'<span class="tag">\s*([\d,]+)\s*talks?\s*</span>', header, code)) == count,
          f'{code} 讲次数不一致')
    title = field(r'<h1[^>]*>(.*?)</h1>', header, code)
    desc = re.search(r'field--name-field-collection-description[^>]*>(.*?)</div>', header, re.S)
    subjects = [plain(t) for t in re.findall(r'<a href="/subjects/[^"]*"[^>]*>(.*?)</a>', header, re.S)]
    talks = {}
    page = 0
    while len(talks) < count:
        data = first if not page else fetch(f'{path}?page={page}')
        table = data.partition('data-display="results--table"')[2].partition('</table>')[0]
        before = len(talks)
        for row in re.findall(r'<tr\b[^>]*>(.*?)</tr>', table, re.S):
            if '<td' not in row or 'views-field-title' not in row:
                continue
            item = re.search(r'<td[^>]*views-field-title[^>]*>.*?<a href="/([0-9]{8})"[^>]*>(.*?)</a>', row, re.S)
            check(item and plain(item[2]), f'{code} 讲次格式变化')
            tid = item[1]
            speakers = [plain(s) for s in re.findall(r'<a href="/speaker/[^"]*"[^>]*>(.*?)</a>', row, re.S)]
            day = field(r'<time datetime="[^"]+"[^>]*>([^<]*)</time>', row, tid)
            check(tid not in talks, f'{code} 重复讲次 {tid}')
            talks[tid] = dict(title=plain(item[2]), speakers=speakers, date=day)
        check(before < len(talks) <= count, f'{code} 分页或讲次数异常')
        page += 1
    return dict(code=code, year=year, title=title, subjects=subjects,
                description=plain(desc[1]) if desc else '', talks=talks)


def lectures(course):
    return {n['id'][5:]: n for n in course['children'] if re.fullmatch(r'talk-[0-9]{8}', n['id'])}


def unique(pairs):
    obj = dict(pairs)
    check(len(obj) == len(pairs), 'JSON 存在重复键')
    return obj


def decode(raw):
    return json.loads(raw.decode('utf-8-sig'), object_pairs_hook=unique)


def dump(obj):
    return (json.dumps(obj, ensure_ascii=False, indent=2, allow_nan=False) + '\n').encode()


def validate(raw):
    check(len(raw) <= LIMIT, '超过 8 MiB，停止更新，请先规划拆分')
    doc = decode(raw)
    check(doc.get('schemaVersion') == 1 and doc.get('id') == 'pirsa-courses' and doc.get('items'),
          '请选择拾流的 PIRSA 双语课程清单（pirsa-courses，版本 1）')
    ids, courses = set(), {}
    private = re.compile(r'[a-z]:[\\/](?!/)|\\\\|file:/{1,3}|(?:^|\s)/(?:users|home|tmp|var|etc|mnt)/|'
                         r'(?:authorization|cookie|password|access_token|token|signature|sessionid|api_key|'
                         r'x-amz-signature|x-goog-signature|sig|auth|secret|expires)\s*[:=]|bearer\s+\S+', re.I)

    def visit(n, depth):
        key = n['id']
        check(isinstance(key, str) and key.strip() and key not in ids, f'编号重复或无效 {key}')
        if depth:
            ids.add(key)
        check(depth <= 16 and len(ids) <= 25000, '条目超过 25000 或超过 16 层，停止更新')
        tags = n.get('tags') or []
        check(isinstance(tags, list) and n['title'].strip() and all(t.strip() for t in tags), f'标题或标签无效 {key}')
        for value in [key, n['title'], n.get('description'), n.get('author'), n.get('revision'), *tags]:
            check(not value or not private.search(unquote(value)), f'含路径或敏感信息 {key}')
        if not depth:
            return
        kind = n['type']
        check(kind in ('group', 'source', 'link', 'scheduled') and
              (kind == 'group') == isinstance(n.get('children'), list), f'条目类型异常 {key}')
        if kind == 'scheduled':
            date.fromisoformat(n['date'])
        else:
            check(n.get('date') is None, f'日期字段异常 {key}')
        for attr in ('url', 'mainlandUrl'):
            value = n.get(attr)
            if attr == 'mainlandUrl' and isinstance(value, str) and not value.strip() and kind != 'scheduled':
                continue
            if value is None and (attr == 'mainlandUrl' or kind not in ('source', 'link')):
                continue
            u = urlsplit(value)
            check(kind != 'scheduled' and u.scheme in ('http', 'https') and u.hostname and '.' in u.hostname
                  and u.username is None and not re.search(r'[\s\\]', value) and not private.search(unquote(value))
                  and not u.path.lower().endswith(('.m3u8', '.mpd')), f'链接异常 {key}')
        for child in n.get('children') or []:
            visit(child, depth + 1)

    visit(doc, 0)
    for topic in doc['items']:
        visit(topic, 1)
        for group in topic['children']:
            year = int(group['id'].removeprefix(topic['id'] + '-'))
            check(group['id'] == f"{topic['id']}-{year:04}", '无法识别年份分组')
            for course in group['children']:
                code = course['id']
                check(re.fullmatch(r'C[0-9]{5}', code) and course['type'] == 'group', f'无法识别课程 {code}')
                courses[code] = (year, course)
    return doc, courses, ids


def binding(target, raw):
    return hashlib.sha256(os.path.normcase(str(target)).encode() + b'\0' + raw).hexdigest()


def scan(target, raw, year):
    doc, courses, ids = validate(raw)
    window = (year - 1, year)
    with ThreadPoolExecutor(3) as pool:
        total, listing = cards(0)
        for size, more in pool.map(cards, range(1, (total + 11) // 12)):
            check(size == total and not listing.keys() & more.keys(), '目录分页变化，请稍后重新扫描')
            listing.update(more)
        check(len(listing) == total, '官网目录不完整')
        recent = {k: v for k, v in listing.items() if v[0] in window}
        print(f'官网目录 {total} 门，{window} 年核对 {len(recent)} 门', flush=True)
        changes, labels = [], {}
        review = {'outside_window_new': [k for k, v in listing.items() if k not in courses and v[0] not in window],
                  'missing_online': [k for k, (y, _) in courses.items() if y in window and k not in listing],
                  'year_changed': [k for k, (y, _) in courses.items() if k in listing and y != listing[k][0]],
                  'missing_talks': {}}
        seen = set(ids)
        for item in pool.map(detail, [(k, v) for k, v in recent.items() if k not in review['year_changed']]):
            code = item['code']
            old = lectures(courses[code][1]) if code in courses else {}
            talks = item['talks']
            missing = sorted(old.keys() - talks.keys())
            if missing:
                review['missing_talks'][code] = missing
            item['new_course'] = code not in courses
            item['order'] = list(talks)
            item['talks'] = {k: v for k, v in talks.items() if k not in old}
            if not item['new_course'] and not item['talks']:
                continue
            if item['new_course']:
                labels[code] = dict(topic='', title='', description='', subjects=[''] * len(item['subjects']))
            for tid in item['talks']:
                check('talk-' + tid not in seen, f'跨课程讲次冲突 {tid}')
                seen.add('talk-' + tid)
                labels[tid] = ''
            changes.append(item)
    work = Path(tempfile.mkdtemp(prefix='pirsa-'))
    plan = dict(binding=binding(target, raw), scanned=date.today().isoformat(), years=window,
                topics={t['id']: t['title'] for t in doc['items']}, review=review, changes=changes)
    (work / 'plan.json').write_bytes(dump(plan))
    (work / 'zh.json').write_bytes(dump(labels))
    print(f"新增课程 {sum(c['new_course'] for c in changes)}，新增讲次 {sum(len(c['talks']) for c in changes)}")
    print(f'需复核 {review}\n工作目录 {work}')
    return work


def chinese(value):
    check(isinstance(value, str) and re.search(r'[\u3400-\u9fff]', value), '请在 zh.json 补齐中文译文')
    return value.strip()


def group(key, title, description='', children=None):
    return dict(id=key, type='group', title=title, description=description, children=children or [])


def amount(n, word):
    return f"{n} {word}" + ('s' if n != 1 else '')


def make_course(item, label):
    code = item['code']
    count = len(item['talks'])
    people = list(dict.fromkeys(s for t in item['talks'].values() for s in t['speakers']))
    header = f"{code}  ·  {count} 讲 / {amount(count, 'lecture')}"
    if people:
        header += '  ·  ' + ', '.join(people)
    if item['description']:
        header += '\n\n' + chinese(label['description']) + '\n\n' + item['description']
    page = dict(id='page-' + code, type='link', title='课程主页 / Collection · ' + code, url=BASE + '/' + code.lower())
    course = group(code, chinese(label['title']) + ' / ' + item['title'], header, [page])
    if item['subjects']:
        check(len(label['subjects']) == len(item['subjects']), f'{code} 主题翻译不完整')
        course['tags'] = [chinese(s) for s in label['subjects']] + item['subjects']
    return course


def make_talk(tid, talk, title, seq):
    check(re.fullmatch('[0-9]{8}', tid), '讲次编号错误')
    summary = '  ·  '.join(filter(None, [talk['date'], ', '.join(talk['speakers']), 'PIRSA ' + tid]))
    return group('talk-' + tid, f"{seq:02}  {chinese(title)} / {talk['title']}", summary, [
        dict(id='video-' + tid, type='source', title='视频 / Video · MP4 · ' + tid, url=BASE + '/' + tid),
        dict(id='pdf-' + tid, type='source', title='课件 / Slides · PDF · ' + tid,
             url=f'https://pdf.pirsa.org/files/{tid}.pdf')])


def add_talks(course, item, labels):
    # Existing lectures keep their relative order and names, including custom numbering.
    old = lectures(course)
    children = course['children']
    order = item['order']
    check(len(order) == len(set(order)) and set(order) - old.keys() == item['talks'].keys(),
          '讲次清单不一致，请重新扫描')
    used = {int(m[1]) for n in old.values() if (m := re.match(r'^(\d+)  ', n['title']))}
    for pos, tid in enumerate(order):
        if tid not in old:
            following = next((old[k] for k in order[pos + 1:] if k in old), None)
            index = children.index(following) if following else len(children)
            seq = pos + 1
            if seq in used:
                seq = max(used) + 1
                index = len(children)
                print(f"{course['id']} 讲次 {tid} 的官网序号已占用，追加为 {seq}，请复核")
            used.add(seq)
            children.insert(index, make_talk(tid, item['talks'][tid], labels[tid], seq))
    count = len(lectures(course))
    if course.get('description'):
        course['description'] = re.sub(
            r'^(' + course['id'] + r'  ·  )\d+ 讲 / \d+ lectures?\b',
            lambda m: m[1] + f"{count} 讲 / {amount(count, 'lecture')}", course['description'], count=1)


def refresh(doc, touched):
    total = talks = 0
    years = []
    for topic in doc['items']:
        n = 0
        for year in topic['children']:
            if year['children']:
                years.append(int(year['id'].rsplit('-', 1)[1]))
            size = len(year['children'])
            count = sum(len(lectures(c)) for c in year['children'])
            n += size
            talks += count
            if year['id'] in touched:
                desc = year.get('description') or ''
                summary = f"{size} 门课程 · {count} 讲 / {amount(size, 'course')} · {amount(count, 'lecture')}"
                if not desc:
                    year['description'] = summary
                else:
                    year['description'] = re.sub(r'^\d+ 门课程 · \d+ 讲 / \d+ courses? · \d+ lectures?\b', summary, desc)
        total += n
        if topic['id'] in touched and topic.get('description'):
            topic['description'] = re.sub(r'^\d+ 门课程 / \d+ courses?\b', f"{n} 门课程 / {amount(n, 'course')}",
                                          topic['description'])
    if doc.get('description'):
        desc = re.sub(r'^[\d,]+ 门课程，[\d,]+ 讲。', f'{total:,} 门课程，{talks:,} 讲。', doc['description'])
        doc['description'] = re.sub(r'(?m)^[\d,]+ courses and [\d,]+ lectures by topic',
                                    f'{total:,} courses and {talks:,} lectures by topic', desc)
    if re.fullmatch(r'PIRSA 物理课程 / Physics Courses · \d{4}–\d{4}', doc['title']):
        doc['title'] = doc['title'][:-9] + f'{min(years)}–{max(years)}'
    doc['revision'] = date.today().isoformat()
    print(f'更新后 {total} 门课程，{talks} 讲')


def merge(target, raw, work):
    doc, courses, _ = validate(raw)
    plan = decode((work / 'plan.json').read_bytes())
    check(plan['binding'] == binding(target, raw), '目标路径或文件内容已变化，请重新扫描')
    check(plan['scanned'] == date.today().isoformat(), '计划已跨日，请重新扫描')
    if not plan['changes']:
        print('没有新增，原文件保持不变')
        return
    labels = decode((work / 'zh.json').read_bytes())
    topics = {t['id']: t for t in doc['items']}
    touched, inserted = set(), {}
    for item in plan['changes']:
        code, year = item['code'], item['year']
        check(year in plan['years'] and re.fullmatch(r'C[0-9]{5}', code), '课程编号或年份异常')
        if item['new_course']:
            label = labels[code]
            key = label['topic']
            check(key in topics and code not in courses, f'{code} 主题无效或课程重复')
            years = topics[key]['children']
            gid = f'{key}-{year}'
            bucket = next((y for y in years if y['id'] == gid), None)
            if bucket is None:
                bucket = group(gid, str(year))
                idx = next((i for i, y in enumerate(years) if int(y['id'].rsplit('-', 1)[1]) < year), len(years))
                years.insert(idx, bucket)
            course = make_course(item, label)
            bucket['children'].insert(inserted.get(gid, 0), course)
            inserted[gid] = inserted.get(gid, 0) + 1
            touched.add(key)
        else:
            local_year, course = courses[code]
            check(year == local_year, f'{code} 年份不匹配')
            gid = next(y['id'] for t in topics.values() for y in t['children'] if course in y['children'])
        touched.add(gid)
        add_talks(course, item, labels)
        print(f"{code} {'新增课程' if item['new_course'] else '补充讲次'} +{len(item['talks'])}")
    refresh(doc, touched)
    data = dump(doc)
    _, _, ids = validate(data)
    print(f'校验通过，{len(ids)} 个节点，{len(data)} 字节')
    return data


def write(target, raw, data):
    with tempfile.NamedTemporaryFile(dir=target.parent, prefix='.pirsa-', delete=False) as out:
        temp = Path(out.name)
        try:
            out.write(data)
            out.flush()
            os.fsync(out.fileno())
        except BaseException:
            out.close()
            temp.unlink(missing_ok=True)
            raise
    try:
        check(temp.read_bytes() == data, '临时文件校验失败')
        backup = target.with_name(target.name + datetime.now().strftime('.%Y%m%d-%H%M%S-%f.bak'))
        check(target.read_bytes() == raw, '写入前原文件已变化，请重新扫描')
        with backup.open('xb') as f:
            f.write(raw)
            f.flush()
            os.fsync(f.fileno())
        check(backup.read_bytes() == raw and target.read_bytes() == raw, '备份或原文件校验失败')
        print(f'备份 {backup}')
        os.replace(temp, target)
        check(target.read_bytes() == data, '写入后文件与预期不一致，请核对备份')
        print(f'已更新 {target}')
    finally:
        temp.unlink(missing_ok=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('action', choices=['scan', 'preview', 'apply'])
    parser.add_argument('--json', type=Path, required=True, help='本次明确指定的 PIRSA 清单路径')
    parser.add_argument('--year', type=int, help='扫描基准年，默认按本地日历年')
    parser.add_argument('--work', type=Path, help='本次扫描输出的临时工作目录')
    args = parser.parse_args()
    check(args.json.is_file() and args.json.suffix.lower() == '.json' and not args.json.is_symlink(),
          '请指定实际存在的 .json 普通文件')
    target = args.json.resolve(strict=True)
    check(target.stat().st_size <= LIMIT, '清单超过 8 MiB')
    raw = target.read_bytes()
    if args.action == 'scan':
        check(args.work is None, '每次扫描自动生成独立工作目录')
        scan(target, raw, args.year or date.today().year)
    else:
        check(args.work and args.year is None, '请用 --work 指定本次扫描工作目录，年份由扫描确定')
        data = merge(target, raw, args.work)
        if data and args.action == 'apply':
            check((args.work / 'preview.json').read_bytes() == data, '预览与待写内容不符，请重新预览')
            write(target, raw, data)
        elif data:
            preview = args.work / 'preview.json'
            check(not preview.is_symlink() and preview.resolve() != target, '预览路径有冲突')
            preview.write_bytes(data)
            print('预览已生成，原文件未变')


if __name__ == '__main__':
    try:
        main()
    except (ValueError, KeyError, OSError, TypeError, AttributeError) as error:
        sys.exit(f'已停止：{error}')
