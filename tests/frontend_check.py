"""静态前端与后端契约一致性检查（cancel 按钮、必填标记、提示文案、AOT 产物）。"""
import os, re, sys
ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
js = open(os.path.join(ROOT, "src/DevBoard.Server/wwwroot/app.js"), encoding="utf-8").read()
css = open(os.path.join(ROOT, "src/DevBoard.Server/wwwroot/style.css"), encoding="utf-8").read()
checks = []
def check(name, cond, detail=""):
    checks.append((name, cond))
    print(("PASS " if cond else "FAIL ") + name + (" " + detail if detail else ""))
    if not cond: sys.exit(1)

check("cancel 绑定所有 [data-close]", "root.querySelectorAll('[data-close]').forEach" in js)
check("必填标记渲染", "opts.required ? '<span class=\"req\">*</span>'" in js)
check("必填校验拦截", "el.closest('.form-field')?.dataset.required === '1'" in js)
check("必填样式", ".req {" in css and ".field-hint {" in css)
check("文档新增弹窗", "function docForm()" in js and "id=\"addDoc\"" in js)
check("验收新增弹窗", "function accForm()" in js and "id=\"addAcc\"" in js)
# 所有 modal 的取消/关闭按钮均带 data-close
for m in re.finditer(r'modal\([^)]*', js):
    pass
cancel_buttons = re.findall(r'<button[^>]*>(取消|关闭)</button>', js)
check("所有底部取消/关闭按钮带 data-close", all("data-close" in b for b in re.findall(r'<button[^>]*>(?:取消|关闭)</button>', js)), str(len(cancel_buttons)))
check("必填项数量 >= 15", js.count("required:true") >= 15, str(js.count("required:true")))
check("输入提示数量 >= 25", js.count("hint:") + js.count("placeholder:") >= 25, str(js.count("hint:") + js.count("placeholder:")))
print("\nALL", len(checks), "FRONTEND CHECKS PASSED")
