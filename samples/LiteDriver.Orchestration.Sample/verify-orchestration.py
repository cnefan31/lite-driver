#!/usr/bin/env python3
"""新会话编排编辑器的端到端验证：多 Session、辅助卡片、连线、保存到文件、导出/导入。"""
import json
import os
import sys
import time
import urllib.request

BASE = os.environ.get("ORCH_BASE", "http://127.0.0.1:8110")
failures = 0


def call(path, payload=None):
    if payload is None:
        req = urllib.request.Request(BASE + path)
    else:
        req = urllib.request.Request(
            BASE + path,
            data=json.dumps(payload).encode(),
            headers={"Content-Type": "application/json"},
            method="POST",
        )
    with urllib.request.urlopen(req, timeout=30) as resp:
        return json.loads(resp.read())


def fail(msg):
    global failures
    failures += 1
    print("  FAIL", msg)
    return 1


def ok(msg):
    print("  ", msg)


def main():
    global failures

    # 1) 文档：多个 Session，每个可有多通道
    r = call("/api/document")
    if not r.get("ok"):
        return fail("读取文档失败") or failures
    doc = r["document"]
    sessions = doc.get("sessions") or []
    print(f"=== 多 Session 配置 ===")
    print(f"  Session 数={len(sessions)}")
    if len(sessions) < 2:
        fail("至少要能管理多个 Session")
    else:
        ok("可管理多个 Session")
    for s in sessions:
        channels = s.get("channels") or []
        print(f"    {s['sessionId']}: {[(c['channelId'], c['direction']) for c in channels]}")
        if not s.get("kindId"):
            fail(f"{s['sessionId']} 缺少协议/帧解析器")
        if not s.get("codecId"):
            fail(f"{s['sessionId']} 缺少编解码器")
        if not channels:
            fail(f"{s['sessionId']} 没有通道")
    multi = any(len(s.get("channels") or []) > 1 for s in sessions)
    if not multi:
        fail("没有任何 Session 含多条通道")
    else:
        ok("存在多通道 Session")

    # 2) 画布：辅助卡片与连线
    canvas = doc.get("canvas") or {}
    cards = canvas.get("cards") or []
    links = canvas.get("links") or []
    print("=== 画布 ===")
    types = {c.get("cardType") for c in cards}
    print(f"  卡片={len(cards)} 类型={sorted(types)} 连线={len(links)}")
    for need in ("session", "transformer", "placeholder", "sink"):
        if need not in types:
            fail(f"缺少 {need} 卡片")
    if not links:
        fail("画布没有连线")
    else:
        ok("卡片之间有连线")

    # 3) 协议与编解码器候选（弹窗编辑用）
    protos = r.get("protocols") or []
    codecs = r.get("codecs") or []
    print(f"=== 可编辑项 ===  协议={len(protos)} codec={len(codecs)}")
    if not protos:
        fail("没有可选协议/帧解析器")
    if not codecs:
        fail("没有可选编解码器")
    with_fields = [p for p in protos if p.get("fields")]
    if not with_fields:
        fail("协议没有可编辑参数")
    else:
        ok(f"{len(with_fields)} 种协议带参数")

    # 4) 保存：写回启动时加载的文件，并验证落盘内容
    print("=== 保存回加载的文件 ===")
    before_path = r.get("filePath")
    if not before_path:
        fail("未关联配置文件，无法验证原地保存")
    else:
        # 改一个无害字段后保存
        doc["name"] = "e2e-" + str(int(time.time()))
        save = call("/api/save", doc)
        if not save.get("ok"):
            fail("保存失败：" + str(save.get("error")))
        else:
            ok(save["save"]["message"])
            with open(before_path, "r", encoding="utf-8") as f:
                on_disk = json.load(f)
            if on_disk.get("name") != doc["name"]:
                fail("文件内容未更新")
            else:
                ok("磁盘文件已写回")
            # 恢复名称，避免测试反复改动仓库文件
            on_disk["name"] = "默认编排"
            with open(before_path, "w", encoding="utf-8") as f:
                json.dump(on_disk, f, ensure_ascii=False, indent=2)
                f.write("\n")

    # 5) 导出两种形态
    print("=== 导出 ===")
    with urllib.request.urlopen(BASE + "/api/export?name=e2e") as resp:
        full = json.loads(resp.read())
        disp = resp.headers.get("Content-Disposition", "")
    if "attachment" not in disp:
        fail("导出缺少下载响应头")
    else:
        ok("带下载响应头")
    if "canvas" not in full or len(full.get("sessions") or []) != len(sessions):
        fail("编排导出缺少画布或 Session 不一致")
    else:
        ok("编排文档含 sessions + canvas")

    with urllib.request.urlopen(BASE + "/api/export?deploy=1") as resp:
        deploy = json.loads(resp.read())
    if "canvas" in deploy or "sessions" not in deploy:
        fail("部署导出应为纯 SessionFileConfig")
    else:
        ok("部署配置为纯 sessions（可直接 --config 启动）")

    # 6) 导入：往返
    print("=== 导入 ===")
    imported = call("/api/import", full)
    if not imported.get("ok"):
        fail("导入失败：" + str(imported.get("error")))
    else:
        back = imported["document"]
        if len(back.get("sessions") or []) != len(sessions):
            fail("导入后 Session 数不一致")
        elif len((back.get("canvas") or {}).get("links") or []) != len(links):
            fail("导入后连线数不一致")
        else:
            ok("导入往返一致")

    return failures


if __name__ == "__main__":
    n = main()
    print(f"{n} CHECK(S) FAILED" if n else "ALL CHECKS PASSED")
    sys.exit(1 if n else 0)
