"""Run with Python 3.13 and the pinned yt-dlp wheel as the only argument. No network."""
import json
from pathlib import Path
import sys
from types import SimpleNamespace
import unittest
from unittest.mock import patch

sys.path.insert(0, sys.argv.pop(1))
from yt_dlp import YoutubeDL

root = Path(__file__).resolve().parents[1] / 'src/VideoDownload/Infrastructure/Extraction'
worker = {'__name__': 'worker'}
exec((root / 'xiaohongshu.py').read_text('utf-8') + '\n' + (root / 'worker.py').read_text('utf-8'), worker)
note_id = '1' * 24
home = 'https://www.xiaohongshu.com/explore'
page = home + '/' + note_id


class Notes(unittest.TestCase):
    def setUp(self):
        self.stream = dict(masterUrl='http://sns-video-v3.xhscdn.com/main.mp4',
                           backupUrls=['https://backup.xhscdn.com/backup.mp4'],
                           format='mp4', size=4096, duration=4500, width=360, height=640,
                           videoCodec='h264', audioCodec='aac')
        video = dict(media=dict(stream={'h264': [self.stream]}), consumer=dict(originVideoKey='private'))
        self.note = dict(noteId=note_id, title='Title', type='video', video=video)
        self.state = dict(user=dict(loggedIn=False), note=dict(noteDetailMap={note_id: dict(note=self.note)}))
        self.request = dict(page=page, op='item', scope=dict(extractor='XiaoHongShu'))

    def run_extract(self):
        html = '<script>window.__INITIAL_STATE__=' + json.dumps(self.state) + '</script>'
        with YoutubeDL({'quiet': True, 'cachedir': False}, auto_init=False) as ydl:
            ie = ydl.get_info_extractor('XiaoHongShu')
            response = SimpleNamespace(url=self.request['page'])
            with patch.object(ie, '_download_webpage_handle', return_value=(html, response)), \
                    patch.object(ydl, 'urlopen', side_effect=AssertionError('unexpected request')):
                return worker['extract'](ydl, self.request)

    def test_primary_only(self):
        item = self.run_extract()
        self.assertEqual(len(item['tracks']), 1)
        self.assertEqual(item['tracks'][0]['address'], 'https://sns-video-v3.xhscdn.com/main.mp4')
        self.assertEqual(item['tracks'][0]['protocol'], 'xhs_primary_mp4')
        self.assertEqual(item['duration'], 4.5)
        self.assertNotIn('backup', json.dumps(item))
        self.assertNotIn('private', json.dumps(item))

    def test_refuse(self):
        for change in [dict(masterUrl=''), dict(masterUrl='https://other.example/main.mp4'),
                       dict(drm=True), dict(encrypted=True), dict(size=None)]:
            with patch.dict(self.stream, change), self.assertRaisesRegex(worker['Rejected'], 'unsupported'):
                self.run_extract()
        self.note['type'] = 'normal'
        with self.assertRaisesRegex(worker['Rejected'], 'not_video'):
            self.run_extract()

    def test_account(self):
        self.request.update(session=[{}], expectedIdentity='2' * 24)
        with self.assertRaisesRegex(worker['Rejected'], 'restricted'):
            self.run_extract()
        self.state['user'] = dict(loggedIn=True, userInfo=dict(userId='3' * 24))
        with self.assertRaisesRegex(worker['Rejected'], 'unverified'):
            self.run_extract()
        self.request.update(expectedIdentity='3' * 24)
        self.assertEqual(self.run_extract()['id'], note_id)
        self.request.update(op='identity', page=home)
        self.assertEqual(self.run_extract(), '3' * 24)

    def test_redirects(self):
        guard = worker['guard']([page], '', check_path=worker['xhs_redirect'])
        for dest, code in [('/login', 'restricted'), ('/404/sec_test', 'unavailable'),
                           ('/captcha', 'challenge'), ('/explore/other', 'blocked')]:
            with self.assertRaisesRegex(worker['Rejected'], code):
                guard('urllib.Request', ('https://www.xiaohongshu.com' + dest,))


if __name__ == '__main__':
    unittest.main()
