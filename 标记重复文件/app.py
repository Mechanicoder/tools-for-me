# -*- coding: utf-8 -*-
"""标记重复文件 —— 本地图形界面小工具（仅依赖 Python 标准库）。

功能：
  1. 检索指定目录下的全部文件，按大小 + SHA-256 内容找出重复文件；
  2. 每组重复文件默认保留 1 个，其余自动勾选，可手动调整；
  3. 一键将已勾选文件移动至 Windows 回收站（可还原）。

启动：python app.py [目录]  —— 会自动打开浏览器界面。
"""

import ctypes
from ctypes import wintypes
import hashlib
import json
import mimetypes
import os
import re
import string
import sys
import threading
import time
import traceback
import uuid
import webbrowser
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import parse_qs, urlparse

BASE_DIR = os.path.dirname(os.path.abspath(__file__))
STATIC_DIR = os.path.join(BASE_DIR, "static")
STATIC_FILES = {
    "/": ("index.html", "text/html; charset=utf-8"),
    "/index.html": ("index.html", "text/html; charset=utf-8"),
    "/style.css": ("style.css", "text/css; charset=utf-8"),
    "/app.js": ("app.js", "application/javascript; charset=utf-8"),
}

CHUNK = 1024 * 1024          # 全量哈希分块大小
SAMPLE = 64 * 1024           # 大文件首尾采样大小
SAMPLE_THRESHOLD = 256 * 1024
FILE_ATTRIBUTE_REPARSE_POINT = 0x0400
FO_DELETE = 0x0003
FOF_SILENT = 0x0004
FOF_NOCONFIRMATION = 0x0010
FOF_ALLOWUNDO = 0x0040
FOF_NOERRORUI = 0x0400


# --------------------------------------------------------------------------- #
# Windows 回收站
# --------------------------------------------------------------------------- #
class SHFILEOPSTRUCTW(ctypes.Structure):
    _fields_ = [
        ("hwnd", wintypes.HWND),
        ("wFunc", wintypes.UINT),
        ("pFrom", wintypes.LPCWSTR),
        ("pTo", wintypes.LPCWSTR),
        ("fFlags", wintypes.WORD),
        ("fAnyOperationsAborted", wintypes.BOOL),
        ("hNameMappings", wintypes.LPVOID),
        ("lpszProgressTitle", wintypes.LPCWSTR),
    ]


def _shell_delete_batch(paths):
    """调用 Shell API 将一批文件移入回收站，返回 (ok, error_message)。"""
    if not paths:
        return True, ""
    buf = ctypes.create_unicode_buffer("\0".join(paths) + "\0\0")
    op = SHFILEOPSTRUCTW()
    op.hwnd = None
    op.wFunc = FO_DELETE
    op.pFrom = ctypes.cast(buf, wintypes.LPCWSTR)
    op.pTo = None
    op.fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI
    op.fAnyOperationsAborted = False
    op.hNameMappings = None
    op.lpszProgressTitle = None
    try:
        res = ctypes.windll.shell32.SHFileOperationW(ctypes.byref(op))
    except Exception as exc:                              # pragma: no cover
        return False, str(exc)
    if res == 0 and not op.fAnyOperationsAborted:
        return True, ""
    hints = {
        0x02: "找不到指定文件",
        0x03: "找不到指定路径",
        0x05: "无法访问（权限不足）",
        0x20: "文件被其他程序占用，无法移动",
        0x43: "文件正被使用，请关闭后重试",
        0x4C7: "操作被取消",
        0x7A3: "文件名或路径无效",
    }
    return False, hints.get(res, "系统错误码 %d (0x%X)" % (res, res))


def is_fixed_drive(path):
    """仅本地固定磁盘支持回收站还原；移动盘/网络盘可能被直接永久删除。"""
    drive = os.path.splitdrive(os.path.abspath(path))[0]
    if not drive:
        return False
    return ctypes.windll.kernel32.GetDriveTypeW(drive + os.sep) == 3  # DRIVE_FIXED


def move_to_recycle_bin(paths):
    """逐批移入回收站；批次失败时逐个重试以定位具体失败文件。

    返回 {"succeeded": [...], "failed": [{"path":..., "reason":...}]}
    """
    succeeded, failed = [], []
    batch_size = 25
    for i in range(0, len(paths), batch_size):
        batch = paths[i:i + batch_size]
        ok, err = _shell_delete_batch(batch)
        if ok:
            succeeded.extend(batch)
            continue
        # 批次失败时逐个重试，区分个别坏文件与整批超长等问题
        for path in batch:
            one_ok, one_err = _shell_delete_batch([path])
            if one_ok:
                succeeded.append(path)
            else:
                failed.append({"path": path, "reason": one_err or err})
    return {"succeeded": succeeded, "failed": failed}


# --------------------------------------------------------------------------- #
# 扫描逻辑
# --------------------------------------------------------------------------- #
def _is_reparse(path):
    try:
        st = os.lstat(path)
        return bool(getattr(st, "st_file_attributes", 0) & FILE_ATTRIBUTE_REPARSE_POINT)
    except OSError:
        return False


def _sample_digest(path, size):
    """大文件快速预筛：读取首 64KB + 尾 64KB。"""
    h = hashlib.sha256()
    with open(path, "rb") as f:
        h.update(f.read(SAMPLE))
        f.seek(max(0, size - SAMPLE))
        h.update(f.read(SAMPLE))
    return h.digest()


def _full_digest(path):
    h = hashlib.sha256()
    with open(path, "rb") as f:
        while True:
            block = f.read(CHUNK)
            if not block:
                break
            h.update(block)
    return h.hexdigest()


def _keep_key(item):
    """默认保留优先级：层级浅 -> 路径短 -> 名称靠前 -> 修改时间早。"""
    rel = item["relpath"]
    return (rel.count(os.sep), len(rel), item["name"].lower(), item["mtime"])


def format_bytes(n):
    for unit in ("B", "KB", "MB", "GB", "TB"):
        if n < 1024 or unit == "TB":
            return "%.1f %s" % (n, unit) if unit != "B" else "%d B" % n
        n /= 1024.0


class ScanState:
    def __init__(self, root):
        self.id = uuid.uuid4().hex
        self.root = os.path.abspath(root)
        self.status = "running"
        self.error = None
        self.start_time = time.time()
        self.total_files = 0        # 已遍历文件数
        self.hashed_files = 0       # 已完成哈希数
        self.candidate_files = 0    # 需要内容哈希的候选文件数
        self.size_groups = 0
        self.skipped = 0            # 跳过的链接/重解析点
        self.errors = []            # 读取失败的文件
        self.groups = []
        self.valid_files = set()    # 允许删除的规范路径集合
        self.cancel_event = threading.Event()

    def progress(self):
        return {
            "scan_id": self.id,
            "status": self.status,
            "root": self.root,
            "total_files": self.total_files,
            "hashed_files": self.hashed_files,
            "candidate_files": self.candidate_files,
            "size_groups": self.size_groups,
            "skipped": self.skipped,
            "error_count": len(self.errors),
            "elapsed": round(time.time() - self.start_time, 1),
        }

    def result(self):
        dup_files = sum(len(g["files"]) for g in self.groups)
        checked = [f for g in self.groups for f in g["files"] if f["checked"]]
        return {
            "scan_id": self.id,
            "status": self.status,
            "root": self.root,
            "summary": {
                "total_files": self.total_files,
                "dup_groups": len(self.groups),
                "dup_files": dup_files,
                "checked_count": len(checked),
                "checked_bytes": sum(f["size"] for f in checked),
                "reclaimable": sum(g["reclaimable"] for g in self.groups),
                "skipped": self.skipped,
                "error_count": len(self.errors),
                "elapsed": round(time.time() - self.start_time, 1),
            },
            "groups": self.groups,
            "errors": self.errors[:50],
        }


SCANS = {}
SCANS_LOCK = threading.Lock()
ACTIVE_SCAN_ID = None


def run_scan(state):
    try:
        root = state.root
        by_size = {}

        for dirpath, dirnames, filenames in os.walk(root, followlinks=False, onerror=None):
            if state.cancel_event.is_set():
                state.status = "cancelled"
                return
            # 跳过 junction / 符号链接目录，避免循环与越界扫描
            kept_dirs = []
            for d in dirnames:
                full = os.path.join(dirpath, d)
                if _is_reparse(full):
                    state.skipped += 1
                else:
                    kept_dirs.append(d)
            dirnames[:] = kept_dirs

            for name in filenames:
                if state.cancel_event.is_set():
                    state.status = "cancelled"
                    return
                full = os.path.join(dirpath, name)
                if _is_reparse(full):
                    state.skipped += 1
                    continue
                try:
                    st = os.lstat(full)
                except OSError as exc:
                    state.errors.append({"path": full, "reason": str(exc)})
                    continue
                rel = os.path.relpath(full, root)
                item = {
                    "path": full,
                    "relpath": rel,
                    "name": name,
                    "size": st.st_size,
                    "mtime": int(st.st_mtime),
                    "checked": False,
                    "keep": False,
                    "hash": "",
                }
                by_size.setdefault(st.st_size, []).append(item)
                state.total_files += 1

        same_size = [items for items in by_size.values() if len(items) >= 2]
        state.size_groups = len(same_size)

        # 第一轮：按大小 -> 首尾采样分组，减少大文件全量读取
        sample_buckets = {}
        for items in same_size:
            size = items[0]["size"]
            if size <= SAMPLE_THRESHOLD:
                sample_buckets.setdefault((size, "full"), []).extend(items)
                continue
            buckets = {}
            for item in items:
                try:
                    sig = _sample_digest(item["path"], size)
                except OSError as exc:
                    state.errors.append({"path": item["path"], "reason": str(exc)})
                    continue
                buckets.setdefault(sig, []).append(item)
            for sig, group in buckets.items():
                if len(group) >= 2:
                    sample_buckets[(size, sig.hex())] = group

        # 第二轮：候选组内做完整 SHA-256 确认
        state.candidate_files = sum(len(items) for items in sample_buckets.values())
        by_hash = {}
        for key, items in sample_buckets.items():
            if len(items) < 2:
                continue
            size = key[0]
            for item in items:
                if state.cancel_event.is_set():
                    state.status = "cancelled"
                    return
                try:
                    digest = _full_digest(item["path"])
                except OSError as exc:
                    state.errors.append({"path": item["path"], "reason": str(exc)})
                    continue
                item["hash"] = digest
                state.hashed_files += 1
                by_hash.setdefault((size, digest), []).append(item)

        groups = []
        gid = 1
        for (_size, _digest), items in by_hash.items():
            if len(items) < 2:
                continue
            items.sort(key=_keep_key)
            items[0]["keep"] = True
            items[0]["checked"] = False
            for item in items[1:]:
                item["checked"] = True
            size = items[0]["size"]
            groups.append({
                "id": "g%d" % gid,
                "size": size,
                "size_text": format_bytes(size),
                "count": len(items),
                "reclaimable": size * (len(items) - 1),
                "reclaimable_text": format_bytes(size * (len(items) - 1)),
                "hash": _digest[:16],
                "files": items,
            })
            gid += 1

        # 可释放空间大的组排在前面
        groups.sort(key=lambda g: (-g["reclaimable"], -g["size"]))
        for idx, g in enumerate(groups, 1):
            g["id"] = "g%d" % idx

        state.groups = groups
        state.valid_files = {
            os.path.normcase(os.path.abspath(f["path"]))
            for g in groups for f in g["files"]
        }
        state.status = "done"
    except Exception:
        state.error = traceback.format_exc()
        state.status = "error"


def start_scan(root):
    global ACTIVE_SCAN_ID
    if not os.path.isdir(root):
        raise ValueError("目录不存在或无法访问：" + root)
    state = ScanState(root)
    with SCANS_LOCK:
        SCANS.clear()
        SCANS[state.id] = state
        ACTIVE_SCAN_ID = state.id
    t = threading.Thread(target=run_scan, args=(state,), daemon=True)
    t.start()
    return state


def get_active_scan(scan_id=None):
    with SCANS_LOCK:
        if scan_id and scan_id in SCANS:
            return SCANS[scan_id]
        if ACTIVE_SCAN_ID and ACTIVE_SCAN_ID in SCANS:
            return SCANS[ACTIVE_SCAN_ID]
        return None


def list_drives():
    drives = []
    for letter in string.ascii_uppercase:
        path = letter + ":\\"
        if os.path.isdir(path):
            drives.append({"name": letter + ": 盘", "path": path})
    return drives


def list_dirs(path):
    if not os.path.isdir(path):
        raise ValueError("目录不存在：" + path)
    result = []
    with os.scandir(path) as it:
        for entry in it:
            try:
                if entry.is_dir(follow_symlinks=False) and not _is_reparse(entry.path):
                    result.append({"name": entry.name, "path": entry.path})
            except OSError:
                continue
    result.sort(key=lambda x: x["name"].lower())
    return result


# --------------------------------------------------------------------------- #
# HTTP 服务
# --------------------------------------------------------------------------- #
class Handler(BaseHTTPRequestHandler):
    server_version = "DupMarker/1.0"

    def log_message(self, fmt, *args):
        # 静默常规访问日志，只打印异常
        pass

    def _send(self, code, data, content_type="application/json; charset=utf-8"):
        if isinstance(data, (dict, list)):
            data = json.dumps(data, ensure_ascii=False).encode("utf-8")
        elif isinstance(data, str):
            data = data.encode("utf-8")
        self.send_response(code)
        self.send_header("Content-Type", content_type)
        self.send_header("Content-Length", str(len(data)))
        self.send_header("Cache-Control", "no-store")
        self.end_headers()
        try:
            self.wfile.write(data)
        except (BrokenPipeError, ConnectionResetError):
            pass

    def _body(self):
        length = int(self.headers.get("Content-Length", "0") or 0)
        if length <= 0 or length > 20 * 1024 * 1024:
            return {}
        try:
            return json.loads(self.rfile.read(length).decode("utf-8"))
        except (ValueError, UnicodeDecodeError):
            return {}

    def do_GET(self):
        parsed = urlparse(self.path)
        path = parsed.path
        query = parse_qs(parsed.query)

        if path in STATIC_FILES:
            name, ctype = STATIC_FILES[path]
            fpath = os.path.join(STATIC_DIR, name)
            try:
                with open(fpath, "rb") as f:
                    self._send(200, f.read(), ctype)
            except OSError:
                self._send(404, {"error": "静态文件缺失：" + name})
            return

        if path == "/api/drives":
            self._send(200, {"drives": list_drives()})
            return

        if path == "/api/browse":
            target = (query.get("path") or [""])[0]
            try:
                self._send(200, {"path": os.path.abspath(target) if target else "",
                                 "dirs": list_dirs(target) if target else []})
            except ValueError as exc:
                self._send(400, {"error": str(exc)})
            return

        if path == "/api/scan/status":
            scan = get_active_scan((query.get("scan_id") or [None])[0])
            if not scan:
                self._send(404, {"error": "没有进行中的扫描"})
                return
            resp = scan.progress()
            resp["errors"] = scan.errors[:20]
            self._send(200, resp)
            return

        if path == "/api/scan/result":
            scan = get_active_scan((query.get("scan_id") or [None])[0])
            if not scan:
                self._send(404, {"error": "没有扫描结果"})
                return
            self._send(200, scan.result())
            return

        self._send(404, {"error": "未知接口"})

    def do_POST(self):
        path = urlparse(self.path).path
        body = self._body()

        if path == "/api/scan":
            target = str(body.get("path", "")).strip()
            if not target:
                self._send(400, {"error": "请选择要扫描的目录"})
                return
            try:
                state = start_scan(target)
            except ValueError as exc:
                self._send(400, {"error": str(exc)})
                return
            self._send(200, {"scan_id": state.id, "root": state.root})
            return

        if path == "/api/scan/cancel":
            scan = get_active_scan(body.get("scan_id"))
            if scan and scan.status == "running":
                scan.cancel_event.set()
            self._send(200, {"ok": True})
            return

        if path == "/api/toggle":
            scan = get_active_scan(body.get("scan_id"))
            if not scan:
                self._send(404, {"error": "没有扫描结果"})
                return
            fpath = os.path.normcase(os.path.abspath(str(body.get("path", ""))))
            if fpath not in scan.valid_files:
                self._send(400, {"error": "文件不在当前扫描结果中"})
                return
            with SCANS_LOCK:
                for g in scan.groups:
                    for f in g["files"]:
                        if os.path.normcase(os.path.abspath(f["path"])) == fpath:
                            f["checked"] = bool(body.get("checked"))
                            f["keep"] = not f["checked"]
                            break
            self._send(200, scan.result())
            return

        if path == "/api/uncheck_all":
            """取消当前扫描结果中全部文件的勾选（全部保留）。"""
            scan = get_active_scan(body.get("scan_id"))
            if not scan:
                self._send(404, {"error": "没有扫描结果"})
                return
            with SCANS_LOCK:
                for g in scan.groups:
                    for f in g["files"]:
                        f["checked"] = False
                        f["keep"] = True
            self._send(200, scan.result())
            return

        if path == "/api/keep":
            """将组内某一文件设为保留（该组仅此文件不勾选，其余勾选）。"""
            scan = get_active_scan(body.get("scan_id"))
            if not scan:
                self._send(404, {"error": "没有扫描结果"})
                return
            fpath = os.path.normcase(os.path.abspath(str(body.get("path", ""))))
            if fpath not in scan.valid_files:
                self._send(400, {"error": "文件不在当前扫描结果中"})
                return
            with SCANS_LOCK:
                for g in scan.groups:
                    if any(os.path.normcase(os.path.abspath(f["path"])) == fpath for f in g["files"]):
                        for f in g["files"]:
                            is_keep = os.path.normcase(os.path.abspath(f["path"])) == fpath
                            f["keep"] = is_keep
                            f["checked"] = not is_keep
                        break
            self._send(200, scan.result())
            return

        if path == "/api/recycle":
            scan = get_active_scan(body.get("scan_id"))
            if not scan or scan.status != "done":
                self._send(400, {"error": "请先完成扫描"})
                return
            paths = body.get("paths") or []
            if not isinstance(paths, list):
                self._send(400, {"error": "参数错误"})
                return
            path_map = {}
            for p in paths:
                raw = os.path.abspath(str(p))
                np = os.path.normcase(raw)
                if np in scan.valid_files and np not in path_map:
                    path_map[np] = raw
            if not path_map:
                self._send(400, {"error": "没有可处理的已勾选文件"})
                return
            if not all(is_fixed_drive(p) for p in path_map.values()):
                self._send(400, {"error": "仅支持本地固定磁盘上的文件移入回收站；移动盘或网络盘可能被永久删除，已阻止操作"})
                return
            outcome = move_to_recycle_bin(list(path_map.keys()))
            outcome["succeeded"] = [path_map[np] for np in outcome["succeeded"]]
            outcome["failed"] = [
                {"path": path_map.get(os.path.normcase(os.path.abspath(f["path"])), f["path"]),
                 "reason": f["reason"]}
                for f in outcome["failed"]
            ]
            removed = {os.path.normcase(p) for p in outcome["succeeded"]}
            with SCANS_LOCK:
                new_groups = []
                for g in scan.groups:
                    remain = [f for f in g["files"]
                              if os.path.normcase(os.path.abspath(f["path"])) not in removed]
                    if len(remain) >= 2:
                        if not any(f["keep"] for f in remain):
                            remain[0]["keep"] = True
                            remain[0]["checked"] = False
                        g["files"] = remain
                        g["count"] = len(remain)
                        g["reclaimable"] = g["size"] * (len(remain) - 1)
                        g["reclaimable_text"] = format_bytes(g["reclaimable"])
                        new_groups.append(g)
                for idx, g in enumerate(new_groups, 1):
                    g["id"] = "g%d" % idx
                scan.groups = new_groups
                scan.valid_files -= removed
            outcome["result"] = scan.result()
            self._send(200, outcome)
            return

        if path == "/api/shutdown":
            self._send(200, {"ok": True})
            threading.Thread(target=self.server.shutdown, daemon=True).start()
            return

        self._send(404, {"error": "未知接口"})


def main():
    os.makedirs(STATIC_DIR, exist_ok=True)
    port = int(os.environ.get("DUPMARKER_PORT") or 0)
    server = ThreadingHTTPServer(("127.0.0.1", port), Handler)
    port = server.server_address[1]
    url = "http://127.0.0.1:%d/" % port
    print("=" * 56)
    print("  标记重复文件 —— 工具已启动")
    print("  界面地址：" + url, flush=True)
    print("  关闭此窗口或按 Ctrl+C 可退出工具", flush=True)
    print("=" * 56, flush=True)
    if len(sys.argv) > 1 and os.path.isdir(sys.argv[1]):
        start_scan(os.path.abspath(sys.argv[1]))
    if os.environ.get("DUPMARKER_NO_BROWSER") != "1":
        threading.Timer(0.4, lambda: webbrowser.open(url)).start()
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        pass
    finally:
        server.server_close()


if __name__ == "__main__":
    main()
