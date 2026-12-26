import json, os, subprocess, time, urllib.request, urllib.error, shutil, sys
BASE="http://127.0.0.1:5199"; DATA="/tmp/db-e2e"; PROJ="/tmp/db-e2e-proj"
shutil.rmtree(DATA, ignore_errors=True); shutil.rmtree(PROJ, ignore_errors=True); os.makedirs(PROJ)
env={**os.environ, "PORT":"5199", "HOST":"127.0.0.1", "DEVBOARD_DATA_DIR":DATA}
srv=subprocess.Popen([os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), "artifacts/aot/server/dev-board")], cwd=os.path.dirname(os.path.dirname(os.path.abspath(__file__))),
    env=env, stdout=open("/tmp/e2e-server.log","w"), stderr=subprocess.STDOUT, text=True)
def req(method, path, body=None, expect=200):
    data=json.dumps(body).encode() if body is not None else None
    r=urllib.request.Request(BASE+path, data=data, method=method,
        headers={"Content-Type":"application/json"} if data else {})
    try:
        with urllib.request.urlopen(r, timeout=10) as resp:
            code=resp.status; text=resp.read().decode()
    except urllib.error.HTTPError as e:
        code=e.code; text=e.read().decode()
    try: j=json.loads(text)
    except: j={"raw":text}
    if code!=expect: print("RESP", method, path, code, text[:400])
    assert code==expect, f"{method} {path} -> {code} (want {expect}): {text[:400]}"
    return j
for i in range(40):
    try: req("GET","/api/health"); break
    except: time.sleep(0.25)
checks=[]
def check(name, cond, detail=""):
    checks.append((name, cond, detail))
    print(("PASS " if cond else "FAIL ")+name+(" "+detail if detail else ""))
    if not cond: sys.exit(1)

# static UI
with urllib.request.urlopen(BASE+"/") as r: html=r.read().decode()
check("static index.html", "dev-board" in html and "/app.js" in html)
with urllib.request.urlopen(BASE+"/app.js") as r: js=r.read().decode()
check("static app.js", "renderRequirements" in js)
with urllib.request.urlopen(BASE+"/style.css") as r: css=r.read().decode()
check("static style.css", ".card-grid" in css)

# health & templates
h=req("GET","/api/health"); check("health", h["data"]["status"]=="ok")
t=req("GET","/api/templates/plan"); check("template plan", t["data"]["schema"]["required"]==["project_id","title"])

# project
p=req("POST","/api/projects",{"name":"E2E 项目","path":PROJ})["data"]
pid=p["id"]
check("create project", p["name"]=="E2E 项目" and p["planCount"]==0)
check("constraints AGENTS.md", os.path.exists(os.path.join(PROJ,"AGENTS.md")))
check("ledger skeleton", os.path.exists(os.path.join(PROJ,"docs","需求台账.md")))

# requirement + acceptance
a=req("POST","/api/acceptance",{"project_id":pid,"id":"A1","must":"背包满时提示","method":"自动测试"})["data"]
check("create acceptance", a["id"]=="A1")
r1=req("POST","/api/requirements",{"project_id":pid,"id":"REQ-001","title":"背包满时提示","acceptance_raw":"A1","status":"有效"})["data"]
check("create requirement", r1["id"]=="REQ-001" and r1["derived_status"]=="unplanned")
check("requirement key 字段存在", r1.get("key")=="REQ-001", str(r1.get("key")))
check("acceptance key 字段存在（id__section 格式）", str(a.get("key","")).startswith("A1__"), str(a.get("key")))
req("POST","/api/library/sync",{"project_id":pid})
check("sync library docs", req("GET","/api/docs",{"project_id":pid})["total"]>=2, str(req("GET","/api/docs",{"project_id":pid})["total"]))

# plan validation: requires requirement_ids
bad=req("POST","/api/plans",{"project_id":pid,"title":"无需求计划"},expect=400)
check("plan requires requirement_ids", any(e["field"]=="requirement_ids" for e in bad["errors"]))
pl=req("POST","/api/plans",{"project_id":pid,"title":"背包提示实现","requirement_ids":["REQ-001"],"config":{"summary":"实现提示","test_cases":[{"title":"用例1"}]}})["data"]
check("create plan with req", pl["requirement_count"]==1 and pl["test_case_count"]==1)
req_doc=req("GET","/api/requirements/REQ-001",{"project_id":pid})["data"]
check("requirement derived planned", req_doc["derived_status"]=="planned" and req_doc["plan_ids"]==[pl["id"]])

# done gate: no passed test_run
bad=req("PUT","/api/plans/"+pl["id"],{"project_id":pid,"status":"done"},expect=400)
check("done gate blocks without passed run", any(e["field"]=="test_runs" for e in bad["errors"]))

# script + manual verification + done gate pass
sc=req("POST","/api/scripts",{"project_id":pid,"name":"冒烟测试","type":"unit","command":"/bin/sleep 1","description":"输出 ok"})["data"]
check("create script", sc["name"]=="冒烟测试")
ln=req("POST","/api/links",{"project_id":pid,"source_type":"plan","source_id":pl["id"],"script_id":sc["id"]})["data"]
check("create link", ln["script_name"]=="冒烟测试")
run=req("POST","/api/test-runs/run/"+sc["id"],{"project_id":pid,"plan_id":pl["id"]})["data"]
check("run script accepted", run["status"] in ("running","passed"))
m=req("POST","/api/test-runs/run/"+sc["id"],{"project_id":pid})["data"]
check("script mutex skipped", m["status"]=="skipped", m["status"])
for _ in range(30):
    rr=req("GET","/api/test-runs/"+run["id"],{"project_id":pid})["data"]
    if rr["status"] not in ("running","queued"): break
    time.sleep(0.2)
check("script run passed", rr["status"]=="passed", rr["status"]); print("RUN plan_id:", rr["plan_id"])
req("PUT","/api/plans/"+pl["id"],{"project_id":pid,"status":"done"})
check("plan done after pass", req("GET","/api/plans/"+pl["id"],{"project_id":pid})["data"]["status"]=="done")
req_doc=req("GET","/api/requirements/REQ-001",{"project_id":pid})["data"]
check("requirement derived implemented", req_doc["derived_status"]=="implemented")

# bug + manual verification
b=req("POST","/api/bugs",{"project_id":pid,"title":"BOSS 不掉血","severity":"critical","type":"战斗","description":"进图 A 后 BOSS 血量不减"})["data"]
check("create bug", b["status"]=="open")
bad=req("POST","/api/bugs",{"project_id":pid,"title":"转需求无计划","status":"transferred"},expect=400)
check("transferred requires plan_id", any(e["field"]=="plan_id" for e in bad["errors"]))
v=req("POST","/api/bugs/"+b["id"]+"/verify",{"project_id":pid,"result":"passed","note":"已复测"})["data"]
check("bug manual verify", v["bug"]["status"]=="closed" and v["run"]["kind"]=="manual")

# 畸形 JSON 请求体 → 400 JSON 错误（而不是 500）
for _path in ["/api/projects", "/api/bugs", "/api/ai/extract", "/api/ai/config", "/api/test-runs/trigger-tokens"]:
    _r = urllib.request.Request(BASE+_path, data=b"{bad json", method="POST", headers={"Content-Type": "application/json"})
    try:
        urllib.request.urlopen(_r); _code, _body = 200, ""
    except urllib.error.HTTPError as _e:
        _code, _body = _e.code, _e.read().decode()
    _msg = ""
    try: _msg = json.loads(_body)["errors"][0]["message"]
    except Exception: _msg = _body[:80]
    check("畸形 JSON 返回 400 "+_path, _code == 400 and "不是合法 JSON" in _msg, f"{_code} {_msg[:60]}")

# 附件上传 → Bug 详情带出附件 → 下载内容一致 → 删除
import uuid, io
_boundary = "----e2e" + uuid.uuid4().hex
_body = ("--%s\r\nContent-Disposition: form-data; name=\"owner_type\"\r\n\r\nbug\r\n"
         "--%s\r\nContent-Disposition: form-data; name=\"owner_id\"\r\n\r\n%s\r\n"
         "--%s\r\nContent-Disposition: form-data; name=\"project_id\"\r\n\r\n%s\r\n"
         "--%s\r\nContent-Disposition: form-data; name=\"file\"; filename=\"e2e-note.txt\"\r\nContent-Type: text/plain\r\n\r\nhello e2e attachment\r\n"
         "--%s--\r\n") % (_boundary, _boundary, b["id"], _boundary, pid, _boundary, _boundary)
_up_req = urllib.request.Request(BASE+"/api/attachments", data=_body.encode(), method="POST",
    headers={"Content-Type": "multipart/form-data; boundary="+_boundary})
with urllib.request.urlopen(_up_req) as _r: up=json.loads(_r.read().decode())
check("attachment upload", up.get("success") and up["data"]["filename"]=="e2e-note.txt", str(up)[:120])
bd=req("GET","/api/bugs/"+b["id"],{"project_id":pid})["data"]
check("bug detail carries attachment", bd["attachment_count"]==1 and bd["attachments"][0]["name"]=="e2e-note.txt", str(bd.get("attachments"))[:120])
with urllib.request.urlopen(BASE+up["data"]["download_url"]) as _r: _txt=_r.read().decode()
check("attachment download content", _txt=="hello e2e attachment", _txt[:60])
delr=req("DELETE","/api/attachments/"+up["data"]["id"],{"project_id":pid})
check("attachment delete", delr.get("success") is True)
check("bug detail attachment gone", req("GET","/api/bugs/"+b["id"],{"project_id":pid})["data"]["attachment_count"]==0)

# doc write-back
d=req("POST","/api/docs",{"project_id":pid,"title":"补充规范","category":"规范","path":"docs/auto-test/补充规范.md","content":"# 补充规范\n\n内容"})["data"]
check("create doc", os.path.exists(os.path.join(PROJ,d["path"])))
# 分类默认落盘目录须与上游 defaultDocRelPath 一致
for cat, expect in [("规范","docs/auto-test/"),("决策","docs/decisions/"),("设计","docs/design/"),("评审报告","docs/reviews/"),("资产目录","docs/assets_catalog/"),("测试报告","reports/")]:
    d2 = req("POST","/api/docs",{"project_id":pid,"title":"目录校验"+cat,"category":cat,"content":"# 目录校验\n"})["data"]
    check("doc 分类落盘 "+cat, d2["path"].startswith(expect) and os.path.exists(os.path.join(PROJ,d2["path"])), d2["path"])

# approval queue
ap=req("POST","/api/approvals",{"project_id":pid,"entity":"script","action":"update","target_id":sc["id"],"payload":{"description":"新说明"},"reason":"测试"})["data"]
check("create approval", ap["status"]=="pending")
dec=req("POST","/api/approvals/"+ap["id"]+"/decide",{"project_id":pid,"approved":True})["data"]
check("approve applied", dec["status"]=="approved" and req("GET","/api/scripts/"+sc["id"],{"project_id":pid})["data"]["description"]=="新说明")

# AI 配置：保存到根 appsettings.json（保留注释）、读回、状态反映 configured
import re as _re
_ai_file = os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), "appsettings.json")
_before = open(_ai_file, encoding="utf-8").read()
_saved = req("POST","/api/ai/config",{"models":[{"id":"e2e-ai","name":"E2E 模型","base_url":"https://ai.example.com/v1","api_key":"sk-e2e","model":"e2e-model"}]})["data"]
check("ai config save", _saved["active"]=="e2e-ai" and _saved["models"][0]["id"]=="e2e-ai", str(_saved)[:120])
_got = req("GET","/api/ai/config")["data"]
check("ai config 读回（非空模型）", _got["models"] and _got["models"][0]["name"]=="E2E 模型" and _got["models"][0]["model"]=="e2e-model", str(_got)[:160])
check("ai config 落盘 appsettings.json", "e2e-model" in open(_ai_file, encoding="utf-8").read())
check("ai config 写回保留注释", "// ── NLog 日志目标与规则" in open(_ai_file, encoding="utf-8").read())
_st = req("GET","/api/ai/status")["data"]
check("ai status configured", _st["configured"] is True and _st["activeName"]=="E2E 模型", str(_st)[:120])
# 还原 AI.Models 为空，避免把测试模型留在产物配置里
req("POST","/api/ai/config",{"active":"","models":[]})
check("ai config 清空后未配置", req("GET","/api/ai/status")["data"]["configured"] is False)

# init-constraints 路由（曾因用 PascalCase 键 Path 取项目路径而 500）
ic=req("POST","/api/projects/"+pid+"/init-constraints",{})
check("init-constraints 路由 200", ic.get("success") is True and ic["data"].get("agents_md") is not None, str(ic)[:160])

# AI extract 走本地 mock OpenAI 兼容服务：正常 JSON / 非 JSON 兜底都不能 500
import threading, http.server as _hs
_mock_mode = {"mode": "json"}
_last_req = [""]
class _MockAi(_hs.BaseHTTPRequestHandler):
    def do_POST(self):
        _n = int(self.headers.get("Content-Length", "0")); _last_req[0] = self.rfile.read(_n).decode("utf-8", "replace")
        if _mock_mode["mode"] == "json":
            content = '{"intent":"intake","response":"已理解，缺优先级","ready":false,"title":"AI 草稿 Bug"}'
        elif _mock_mode["mode"] == "pseudo":
            content = '{\n    intent: "intake",\n    ready: true,\n    title: "伪 JSON 草稿"\n}'
        elif _mock_mode["mode"] == "repairable":
            # 第一轮：Markdown 长文（不守 JSON 指令）；修复轮（messages 里有 assistant 原文）：返回严格 JSON
            _payload = json.loads(_last_req[0]) if _last_req else {}
            _is_repair = any(m.get("role") == "assistant" for m in _payload.get("messages", []))
            content = ('{"intent":"intake","ready":true,"title":"修复轮拿到的草稿"}' if _is_repair
                       else "## 修复计划\n\n- 第一步\n- 第二步")
        elif _mock_mode["mode"] == "nointent":
            content = '{"title":"漏 intent 的草稿","severity":"high"}'
        elif _mock_mode["mode"] == "plandraft":
            content = '{"title":"AI 计划草稿","category":"战斗","priority":"P1","summary":"修复 BOSS 不掉血","acceptance":"血量正常下降","test_cases":[{"title":"用例1"}],"requirement_ids":[]}'
        else:
            content = '好的，我理解为 {intent: intake, 未加引号的伪 JSON} 请补充严重度'
        body = json.dumps({"choices":[{"message":{"role":"assistant","content":content}}]}).encode()
        self.send_response(200); self.send_header("Content-Type","application/json"); self.send_header("Content-Length", str(len(body))); self.end_headers(); self.wfile.write(body)
    def log_message(self, *a): pass
_srv = _hs.ThreadingHTTPServer(("127.0.0.1", 0), _MockAi)
_mock_port = _srv.server_address[1]
threading.Thread(target=_srv.serve_forever, daemon=True).start()
req("POST","/api/ai/config",{"models":[{"id":"mock","name":"Mock","base_url":"http://127.0.0.1:%d/v1" % _mock_port,"api_key":"sk-mock","model":"mock-1"}]})
ex1=req("POST","/api/ai/extract",{"entity":"bug","project_id":pid,"text":"地图 A 的 BOSS 不掉血"})
check("ai extract 解析 JSON", ex1["data"].get("intent")=="intake" and ex1["data"].get("title")=="AI 草稿 Bug", str(ex1)[:160])
_mock_mode["mode"]="prose"
ex2=req("POST","/api/ai/extract",{"entity":"plan","project_id":pid,"text":"给这个 bug 排个计划"})
check("ai extract 非 JSON 不 500（收编成草稿）", ex2.get("success") is True and ex2["data"].get("intent")=="intake" and ex2["data"].get("title"), str(ex2)[:160])
check("收编草稿带 summary（保留模型原文）", "请补充严重度" in (ex2["data"].get("summary") or ""), str(ex2["data"].get("summary"))[:80])
# 模型返回「伪 JSON」（键不带引号，用户实际报的 500）也不能 500；漏 intent 的草稿对象按 intake 处理
_mock_mode["mode"]="pseudo"
_px=req("POST","/api/ai/extract",{"entity":"plan","project_id":pid,"text":"排个计划"})
check("ai extract 伪 JSON 不 500", _px.get("success") is True, str(_px)[:120])
_mock_mode["mode"]="nointent"
_pn=req("POST","/api/ai/extract",{"entity":"bug","project_id":pid,"text":"再描述一个 bug"})
check("ai extract 漏 intent 的草稿按 intake", _pn["data"].get("intent")=="intake" and _pn["data"].get("title")=="漏 intent 的草稿", str(_pn)[:160])
_mock_mode["mode"]="repairable"
_pr=req("POST","/api/ai/extract",{"entity":"plan","project_id":pid,"text":"给这个 bug 排计划"})
check("ai extract 非 JSON 自动再问一轮拿到草稿", _pr["data"].get("intent")=="intake" and _pr["data"].get("title")=="修复轮拿到的草稿", str(_pr)[:160])
# 「⚡ 直接生成草稿」：force=true 时提示词里带硬性要求
_mock_mode["mode"]="json"
_fc=req("POST","/api/ai/extract",{"entity":"plan","project_id":pid,"text":"随便说点什么","force":True})
check("ai extract force=true 可带", _fc.get("success") is True, str(_fc)[:120])
check("force=true 提示词要求直接出草稿", "直接生成草稿" in json.dumps(json.loads(_last_req[0]), ensure_ascii=False), "")
# /api/ai/plan-draft 支持纯描述（无 bug_id）
_mock_mode["mode"]="plandraft"
_pd=req("POST","/api/ai/plan-draft",{"project_id":pid,"text":"修复 BOSS 不掉血"})
check("ai plan-draft 支持 text 输入", _pd.get("success") is True and _pd["data"].get("title")=="AI 计划草稿", str(_pd)[:160])
# /api/ai/quick-requirement 一键补需求
_qr=req("POST","/api/ai/quick-requirement",{"project_id":pid,"title":"AI 计划的需求"})
check("ai quick-requirement 建需求并返回编号", _qr.get("success") is True and (_qr["data"].get("id") or "").startswith("REQ-AI-"), str(_qr)[:160])
# 计划草稿按前端 payload 形状（config 里带 summary/acceptance/test_cases）可创建
_pl2=req("POST","/api/plans",{"project_id":pid,"title":"AI 生成的计划","category":"地图","priority":"P1","status":"planning",
    "requirement_ids":[_qr["data"]["id"]],"config":{"summary":"概述","acceptance":"验收","test_cases":[{"title":"用例1","detail":"步骤"}]}})
check("AI 计划草稿可按 config 形状创建", _pl2.get("success") is True and _pl2["data"]["test_case_count"]==1, str(_pl2)[:160])
# 删除计划后，需求里残留的 plan_ids 能被 cleanup-links 清掉且需求可再删除
req("DELETE","/api/plans/"+_pl2["data"]["id"],{"project_id":pid})
_cl=req("POST","/api/requirements/cleanup-links",{"project_id":pid})
_removed=[r["id"] for r in (_cl["data"].get("cleaned") or [])]
check("cleanup-links 清掉悬挂 plan_ids", _qr["data"]["id"] in _removed, str(_cl)[:200])
check("清理后需求可删除", req("DELETE","/api/requirements/"+_qr["data"]["id"],{"project_id":pid}).get("success") is True)
_srv.shutdown(); _srv.server_close()
req("POST","/api/ai/config",{"active":"","models":[]})

# token auth check (separate server would be needed; skip)
# Ctrl+C / SIGINT 正常退出
import signal
srv.send_signal(signal.SIGINT)
try:
    out = srv.communicate(timeout=8)[0]
except subprocess.TimeoutExpired:
    srv.kill()
    raise AssertionError("SIGINT 未能退出服务")
check("ctrl+c 退出码 0", srv.returncode == 0, str(srv.returncode))

print("\nALL", len(checks), "CHECKS PASSED")
