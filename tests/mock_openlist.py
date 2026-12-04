#!/usr/bin/env python3
"""
极简 OpenList Mock，用于本地验证 Docker 清理器。

用法:
    python tests/mock_openlist.py                 # http://127.0.0.1:18090
    MOCK_RISK=1 python tests/mock_openlist.py     # fs/remove 返回 990019
    MOCK_BLOCK=1 python tests/mock_openlist.py    # fs/remove 返回 HTTP 405

只实现 /api/auth/login、/api/fs/list、/api/fs/remove、/api/fs/get。
"""
import json
import os
import sys
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import urlparse

MB = 1024 * 1024

# path -> list of (name, is_dir, size, modified)
TREE = {
    "/115网盘/国产": [
        ("正常影片A", True, 0, "2026-01-01T00:00:00Z"),
        ("正常影片B", True, 0, "2026-01-01T00:00:00Z"),
        ("图集目录", True, 0, "2026-01-01T00:00:00Z"),
        ("碎文件目录", True, 0, "2026-01-01T00:00:00Z"),
        ("空目录", True, 0, "2026-01-01T00:00:00Z"),
        ("推广站｜禁片天堂｜", True, 0, "2026-01-01T00:00:00Z"),
        ("1024社区.apk", False, 2 * MB, "2026-01-01T00:00:00Z"),
        ("最新地址.txt", False, 1 * 1024, "2026-01-01T00:00:00Z"),
    ],
    "/115网盘/国产/正常影片A": [
        ("movie.mp4", False, 150 * MB, "2026-01-01T00:00:00Z"),
        ("poster.jpg", False, 1 * MB, "2026-01-01T00:00:00Z"),
        ("movie.nfo", False, 2 * 1024, "2026-01-01T00:00:00Z"),
    ],
    "/115网盘/国产/正常影片B": [
        ("main-video.mp4", False, 200 * MB, "2026-01-01T00:00:00Z"),
        ("最新地址.txt", False, 1 * 1024, "2026-01-01T00:00:00Z"),
        ("礼物.apk", False, 3 * MB, "2026-01-01T00:00:00Z"),
    ],
    "/115网盘/国产/图集目录": [
        (f"photo{i}.jpg", False, 5 * MB, "2026-01-01T00:00:00Z") for i in range(1, 7)
    ],
    "/115网盘/国产/碎文件目录": [
        (f"推广{i}.url", False, 1024, "2026-01-01T00:00:00Z") for i in range(1, 7)
    ],
    "/115网盘/国产/空目录": [],
    "/115网盘/国产/推广站｜禁片天堂｜": [
        ("宣传.txt", False, 1024, "2026-01-01T00:00:00Z"),
    ],
}

REMOVED = []
TOKEN = "mock-token"
RISK = os.environ.get("MOCK_RISK") == "1"
BLOCK = os.environ.get("MOCK_BLOCK") == "1"


def parent_of(path):
    if path == "/":
        return "/"
    return path.rsplit("/", 1)[0] or "/"


def remove_subtree(path):
    prefix = path.rstrip("/") + "/"
    for key in list(TREE.keys()):
        if key == path or key.startswith(prefix):
            del TREE[key]


class Handler(BaseHTTPRequestHandler):
    def log_message(self, fmt, *args):
        sys.stderr.write("[mock] " + fmt % args + "\n")

    def send_json(self, obj, status=200):
        data = json.dumps(obj, ensure_ascii=False).encode("utf-8")
        self.send_response(status)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def read_json(self):
        length = int(self.headers.get("Content-Length", "0"))
        return json.loads(self.rfile.read(length) or b"{}")

    def do_GET(self):
        if urlparse(self.path).path == "/_removed":
            self.send_json({"removed": REMOVED})
        elif urlparse(self.path).path == "/_health":
            self.send_json({"ok": True})
        else:
            self.send_json({"code": 404, "message": "not found"}, 404)

    def do_POST(self):
        path = urlparse(self.path).path
        try:
            body = self.read_json()
        except Exception:
            self.send_json({"code": 400, "message": "bad json"}, 400)
            return

        if path == "/api/auth/login":
            if body.get("username") and body.get("password"):
                self.send_json({"code": 200, "message": "success", "data": {"token": TOKEN}})
            else:
                self.send_json({"code": 401, "message": "bad credentials"})
            return

        auth = self.headers.get("Authorization", "")
        if auth != TOKEN:
            self.send_json({"code": 401, "message": "unauthorized"})
            return

        if path == "/api/fs/list":
            dir_path = body.get("path", "/")
            if dir_path not in TREE:
                self.send_json({"code": 200, "message": "success",
                                "data": {"content": [], "total": 0}})
                return
            content = [
                {"name": name, "size": size, "is_dir": is_dir, "modified": modified}
                for name, is_dir, size, modified in TREE[dir_path]
            ]
            self.send_json({"code": 200, "message": "success",
                            "data": {"content": content, "total": len(content)}})
            return

        if path == "/api/fs/get":
            self.send_json({"code": 200, "message": "success",
                            "data": {"name": body.get("path", "").split("/")[-1]}})
            return

        if path == "/api/fs/remove":
            if BLOCK:
                self.send_response(405)
                self.send_header("Content-Type", "application/json")
                self.end_headers()
                self.wfile.write(b'{"code":405,"message":"blocked"}')
                return
            if RISK:
                self.send_json({"code": 990019, "message": "990019 async lock"})
                return

            dir_path = body.get("dir", "/")
            names = body.get("names", [])
            kept = []
            removed_here = []
            for entry in TREE.get(dir_path, []):
                if entry[0] in names:
                    removed_here.append(entry[0])
                    full = dir_path.rstrip("/") + "/" + entry[0]
                    if entry[1]:
                        remove_subtree(full)
                    else:
                        # 统计文件大小
                        REMOVED.append({"dir": dir_path, "name": entry[0],
                                        "isDir": False, "size": entry[2]})
                else:
                    kept.append(entry)
            for name in names:
                if name not in removed_here:
                    # 不在直接子项里也记录一次（便于观察异常请求）
                    REMOVED.append({"dir": dir_path, "name": name,
                                    "isDir": None, "size": 0})
            TREE[dir_path] = kept
            self.send_json({"code": 200, "message": "success"})
            return

        self.send_json({"code": 404, "message": "not found"}, 404)


if __name__ == "__main__":
    port = int(os.environ.get("MOCK_PORT", "18090"))
    print(f"Mock OpenList listening on http://127.0.0.1:{port}")
    print(f"RISK={RISK} BLOCK={BLOCK}")
    ThreadingHTTPServer(("0.0.0.0", port), Handler).serve_forever()
