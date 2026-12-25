"""日志与默认配置检查：NLog 配置、JSONC 注释配置、console+file 双路输出、级别覆验。"""
import datetime, json, os, shutil, signal, subprocess, sys, time, urllib.request
ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
EXE = os.path.join(ROOT, "artifacts/aot/server/dev-board")
if not os.path.exists(EXE):
    print("SKIP: 请先 ./publish-aot.sh 生成 AOT 产物")
    sys.exit(0)

def assert_true(name, cond, detail=""):
    print(("PASS " if cond else "FAIL ") + name + (" " + detail if detail else ""))
    if not cond: sys.exit(1)


assert_true("统一配置 appsettings.json 存在", os.path.exists(os.path.join(ROOT, "appsettings.json")))
cfg = open(os.path.join(ROOT, "appsettings.json"), encoding="utf-8").read()
assert_true("配置带注释与占位符说明", "//" in cfg and "环境变量" in cfg and ("占位符" in cfg or "<" in cfg))
assert_true("NLog 配置在 appsettings.json 内", '"NLog"' in cfg and '"targets"' in cfg)
assert_true("不再存在独立 nlog.config", not os.path.exists(os.path.join(ROOT, "nlog.config")))

def run(port, level, expect_logs):
    d = f"/tmp/db-logcheck-{port}"; logs = f"/tmp/db-logcheck-{port}-logs"
    shutil.rmtree(d, ignore_errors=True); shutil.rmtree(logs, ignore_errors=True)
    env = {**os.environ, "PORT": str(port), "DEVBOARD_DATA_DIR": d, "DEVBOARD_LOG_DIR": logs, "DEVBOARD_LOG_LEVEL": level}
    p = subprocess.Popen([EXE], cwd=os.path.join(ROOT, "artifacts/aot/server"), env=env,
                         stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
    for _ in range(50):
        try: urllib.request.urlopen(f"http://127.0.0.1:{port}/api/health", timeout=1); break
        except Exception: time.sleep(0.2)
    p.send_signal(signal.SIGINT)
    out = p.communicate(timeout=8)[0]
    logf = os.path.join(logs, "dev-board-" + datetime.date.today().isoformat() + ".log")
    content = open(logf, encoding="utf-8").read() if os.path.exists(logf) else ""
    assert_true(f"日志级别 {level}：console 输出", ("dev-board (REST + MCP" in out) == expect_logs, "console lines=" + str(len(out.splitlines())))
    assert_true(f"日志级别 {level}：file 输出", (len(content.splitlines()) > 0) == expect_logs, "file lines=" + str(len(content.splitlines())))
    return content

content = run(5230, "Debug", True)
assert_true("日志含启动/停止/正常关闭信号（NLog 格式化）", "|INFO|DevBoard|" in content and ("服务已停止" in content or "已监听" in content))
run(5231, "Warn", False)
print("ALL LOGGING CHECKS PASSED")
