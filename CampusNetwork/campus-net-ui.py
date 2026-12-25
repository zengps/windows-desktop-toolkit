"""Desktop UI for the campus network reconnect tool."""

from __future__ import annotations

import json
import os
import subprocess
import sys
import threading
import time
import tkinter as tk
from pathlib import Path
from tkinter import messagebox, ttk

HERE = Path(__file__).resolve().parent
if str(HERE) not in sys.path:
    sys.path.insert(0, str(HERE))

import srun


# wscript.exe 一律用绝对路径。桌面快捷方式继承来的 PATH 不可信，相对名
# 解析失败时 Popen 抛的是 FileNotFoundError，跟"守护起不来"混在一起难查。
WSCRIPT = Path(os.environ.get("SystemRoot", r"C:\Windows")) / "System32" / "wscript.exe"


COLORS = {
    "window": "#101820",
    "panel": "#17232d",
    "panel_alt": "#1d2c38",
    "line": "#2d404d",
    "text": "#edf4f7",
    "muted": "#9cafb8",
    "online": "#35c98b",
    "stale": "#f1b955",
    "waiting": "#f1b955",
    "offline": "#e36d6d",
    "accent": "#67bff2",
}


class CampusNetApp(tk.Tk):
    def __init__(self) -> None:
        super().__init__()
        self.title("校园网重连")
        self.geometry("720x540")
        self.configure(bg=COLORS["window"])
        self.cfg = srun.load_config()
        self.busy = False
        self.status_var = tk.StringVar(value="正在检查网络…")
        self.detail_var = tk.StringVar(value="")
        self.account_var = tk.StringVar(value="-")
        self.ip_var = tk.StringVar(value="-")
        self.daemon_var = tk.StringVar()
        self.host_var = tk.StringVar(value=self.cfg.get("host") or "-")
        self.wifi_var = tk.StringVar(value=self.cfg.get("wifi_ssid") or "-")
        # 后台线程靠这个标志判断界面还在不在，见 _worker 与 _on_close。
        self.alive = True
        self.last_state = "checking"
        self.repair_after = None
        self.startup_var = tk.StringVar(value="开机自启：正在读取…")
        self.startup_enabled = None
        self.startup_can_toggle = False
        self.startup_pending = False
        self.startup_after = None
        self._build_style()
        self._build_ui()
        self.protocol("WM_DELETE_WINDOW", self._on_close)
        self.after(150, self.refresh)
        self._refresh_startup()

    def _build_style(self) -> None:
        style = ttk.Style(self)
        style.theme_use("clam")
        style.configure("TFrame", background=COLORS["window"])
        style.configure("Panel.TFrame", background=COLORS["panel"])
        font = "Microsoft YaHei UI"
        style.configure("TLabel", background=COLORS["window"], foreground=COLORS["text"], font=(font, 10))
        style.configure("Muted.TLabel", foreground=COLORS["muted"], font=(font, 9))
        style.configure("Panel.TLabel", background=COLORS["panel"])
        style.configure("Panel.Muted.TLabel", background=COLORS["panel"])
        style.configure("Title.TLabel", font=(font, 16, "bold"))
        style.configure("Status.Panel.TLabel", font=(font, 15, "bold"))
        style.configure("TButton", background=COLORS["panel_alt"], foreground=COLORS["text"],
                        borderwidth=0, padding=(14, 8), width=0, font=(font, 9))
        style.map("TButton", background=[("disabled", COLORS["line"]), ("active", "#32536a")],
                  foreground=[("disabled", COLORS["muted"])])
        style.configure("Accent.TButton", background=COLORS["accent"], foreground=COLORS["window"])
        style.map("Accent.TButton", background=[("disabled", COLORS["line"]), ("active", "#99d7ff")])
        style.configure("TEntry", fieldbackground=COLORS["panel_alt"], foreground=COLORS["text"],
                        insertcolor=COLORS["text"], borderwidth=0, padding=7)
        style.configure("TScrollbar", background=COLORS["line"], troughcolor=COLORS["panel"],
                        arrowcolor=COLORS["muted"], borderwidth=0)
        style.map("TScrollbar", background=[("active", "#42647b")])

    def _build_ui(self) -> None:
        root = ttk.Frame(self, padding=18)
        root.pack(fill="both", expand=True)

        header = ttk.Frame(root)
        header.pack(fill="x", pady=(0, 12))
        ttk.Label(header, text="校园网重连", style="Title.TLabel").pack(side="left")
        ttk.Label(header, text="深澜认证与网络守护", style="Muted.TLabel").pack(side="left", padx=(12, 0), pady=(6, 0))
        self.refresh_button = ttk.Button(header, text="刷新状态", command=self.refresh)
        self.refresh_button.pack(side="right")

        # 窄窗或长错误只滚动中间内容；刷新与主要操作始终可见。
        viewport = ttk.Frame(root)
        viewport.pack(fill="both", expand=True)
        viewport.columnconfigure(0, weight=1)
        viewport.rowconfigure(0, weight=1)
        canvas = tk.Canvas(viewport, height=1, width=1, bg=COLORS["window"], highlightthickness=0, yscrollincrement=18)
        canvas.grid(row=0, column=0, sticky="nsew")
        scroll = ttk.Scrollbar(viewport, orient="vertical", command=canvas.yview)
        scroll.grid(row=0, column=1, sticky="ns")
        canvas.configure(yscrollcommand=scroll.set)
        body = ttk.Frame(canvas)
        window = canvas.create_window(0, 0, anchor="nw", window=body)

        def layout(_event):
            height = body.winfo_reqheight()
            canvas.itemconfigure(window, width=canvas.winfo_width())
            canvas.configure(scrollregion=(0, 0, canvas.winfo_width(), height))
            if height > canvas.winfo_height():
                scroll.grid()
            else:
                scroll.grid_remove()

        body.bind("<Configure>", layout)
        canvas.bind("<Configure>", layout)
        self.bind("<MouseWheel>", lambda e: canvas.yview_scroll(-3 if e.delta > 0 else 3, "units"))
        self.bind("<Prior>", lambda _: canvas.yview_scroll(-1, "pages"))
        self.bind("<Next>", lambda _: canvas.yview_scroll(1, "pages"))

        status_panel = ttk.Frame(body, style="Panel.TFrame", padding=(16, 14))
        status_panel.pack(fill="x")
        top = ttk.Frame(status_panel, style="Panel.TFrame")
        top.pack(fill="x")
        self.status_dot = tk.Canvas(top, width=22, height=22, bg=COLORS["panel"], highlightthickness=0)
        self.status_dot.pack(side="left", padx=(0, 9))
        self.status_label = ttk.Label(top, textvariable=self.status_var, style="Status.Panel.TLabel")
        self.status_label.pack(side="left")
        self.daemon_label = ttk.Label(top, textvariable=self.daemon_var, style="Panel.Muted.TLabel")
        self.daemon_label.pack(side="right")
        self._wrapped_label(status_panel, textvariable=self.detail_var, style="Panel.Muted.TLabel").pack(
            fill="x", pady=(6, 0))

        info = ttk.Frame(body, style="Panel.TFrame", padding=(16, 10))
        info.pack(fill="x", pady=(12, 0))
        self._info_row(info, "账号", self.account_var, 0)
        self._info_row(info, "本机 IP", self.ip_var, 1)
        self._info_row(info, "认证门户", self.host_var, 2)
        self._info_row(info, "目标 Wi-Fi", self.wifi_var, 3)

        startup = ttk.Frame(body)
        startup.pack(fill="x", pady=(12, 0))
        startup.columnconfigure(0, weight=1)
        self._wrapped_label(startup, textvariable=self.startup_var).grid(row=0, column=0, sticky="ew", padx=(0, 10))
        ttk.Label(startup, text="仅控制下次登录时是否启动守护，不影响当前运行状态。", style="Muted.TLabel").grid(
            row=1, column=0, sticky="w", pady=(2, 0))
        self.startup_button = ttk.Button(startup, text="开启自启", state="disabled", command=self.toggle_startup)
        self.startup_button.grid(row=0, column=1, rowspan=2, sticky="e")
        self.startup_button.bind("<FocusIn>", lambda _: canvas.yview_moveto(1))
        self._wrapped_label(
            body, style="Muted.TLabel",
            text="守护运行中不会抢回手动切换的 Wi-Fi。点击「登录 / 修复网络」可主动切回目标网络并认证。",
        ).pack(fill="x", pady=(12, 0))

        actions = ttk.Frame(root)
        actions.pack(fill="x", pady=(12, 0))
        self.login_button = ttk.Button(actions, text="登录 / 修复网络", style="Accent.TButton", command=self.login)
        self.login_button.pack(side="left")
        self.start_button = ttk.Button(actions, text="启动守护", command=self.start_daemon)
        self.start_button.pack(side="left", padx=(8, 0))
        self.stop_button = ttk.Button(actions, text="停止守护", command=self.stop_daemon)
        self.stop_button.pack(side="left", padx=(8, 0))
        ttk.Button(actions, text="设置账号", command=self.credentials).pack(side="right")
        ttk.Button(actions, text="查看日志", command=self.view_log).pack(side="right", padx=(0, 8))

        self.update_idletasks()
        self.minsize(max(650, actions.winfo_reqwidth() + 36), 490)

    @staticmethod
    def _wrapped_label(parent, **options):
        # 让容器分配可用宽度，文字只决定高度，避免长中文挤掉相邻控件。
        label = ttk.Label(parent, width=1, justify="left", **options)
        label.bind("<Configure>", lambda e: label.configure(wraplength=max(1, e.width - 4)))
        return label

    def _info_row(self, parent: ttk.Frame, name: str, variable: tk.StringVar, row: int) -> None:
        ttk.Label(parent, text=name, style="Panel.Muted.TLabel", width=14).grid(row=row, column=0, sticky="w", pady=3)
        self._wrapped_label(parent, textvariable=variable, style="Panel.TLabel").grid(row=row, column=1, sticky="ew", pady=3)
        parent.columnconfigure(1, weight=1)

    @staticmethod
    def _startup_command(action: str) -> dict:
        result = subprocess.run(
            [str(HERE / "bin" / "CampusNet.exe"), "--startup", action],
            cwd=str(HERE), capture_output=True, encoding="utf-8", timeout=15,
            creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0x08000000),
        )
        state = json.loads(result.stdout)
        if not isinstance(state, dict) or not isinstance(state.get("enabled"), bool) or not isinstance(state.get("canToggle"), bool) or not isinstance(state.get("text"), str):
            raise RuntimeError("自启控制器返回了无效状态。")
        if result.returncode and not state.get("error"):
            raise RuntimeError(result.stderr.strip() or "自启控制器退出码：%s" % result.returncode)
        return state

    def _refresh_startup(self, toggle: bool = False) -> None:
        self.startup_after = None
        if not self.alive or self.startup_pending:
            return
        self.startup_pending = True
        self._show_daemon()
        self.startup_button.configure(state="disabled")
        expected = self.startup_enabled

        def worker():
            state = None
            error = None
            try:
                state = self._startup_command("status")
                # External Startup changes win over a stale button caption.
                if toggle and state["canToggle"] and state["enabled"] == expected:
                    state = self._startup_command("off" if state["enabled"] else "on")
                error = state.get("error")
            except Exception as exc:
                error = str(exc) or type(exc).__name__
            if self.alive:
                try:
                    self.after(0, self._startup_done, state, error, toggle)
                except RuntimeError:
                    pass

        threading.Thread(target=worker, daemon=True).start()

    def _startup_done(self, state, error, toggle: bool) -> None:
        if not self.alive:
            return
        self.startup_pending = False
        if state is None:
            self.startup_enabled = None
            self.startup_can_toggle = False
            self.startup_var.set("开机自启：读取失败 · " + str(error))
        else:
            self.startup_enabled = state["enabled"]
            self.startup_can_toggle = state["canToggle"]
            self.startup_var.set(state["text"])
        self.startup_button.configure(
            text="关闭自启" if self.startup_enabled else "开启自启",
            state="normal" if self.startup_can_toggle else "disabled",
        )
        self.startup_after = self.after(3000, self._refresh_startup)
        if toggle and error:
            messagebox.showerror("无法修改开机自启", str(error), parent=self)

    def toggle_startup(self) -> None:
        if self.startup_pending or not self.startup_can_toggle:
            return
        if self.startup_after is not None:
            self.after_cancel(self.startup_after)
        self._refresh_startup(toggle=True)

    def _show_daemon(self) -> None:
        running = srun.daemon_running()
        self.daemon_var.set("守护运行中" if running else "守护未运行")
        # 原有启动动作会先停再启；运行中明确提示实际行为。
        self.start_button.configure(text="重启守护" if running else "启动守护")
        self.stop_button.configure(state="normal" if running and not self.busy else "disabled")

    def _set_busy(self, busy: bool) -> None:
        self.busy = busy
        state = "disabled" if busy else "normal"
        for button in (self.refresh_button, self.login_button, self.start_button):
            button.configure(state=state)
        self._show_daemon()

    def _run(self, operation, done=None) -> None:
        if self.busy:
            return
        self._set_busy(True)
        threading.Thread(target=self._worker, args=(operation, done), daemon=True).start()

    def _worker(self, operation, done) -> None:
        # srun 用 SystemExit 报"还没保存密码"这类用户能自己修的错
        # (srun.py:161)。SystemExit 不是 Exception 的子类，只捕 Exception
        # 会让它逃到线程顶层: _finish 永不执行，busy 永远为 True，
        # 四个按钮一起灰死，而且屏幕上一句提示都没有。
        try:
            result = operation()
            error = None
        except (Exception, SystemExit) as exc:
            result = None
            error = exc
        # 窗口可能在请求飞行中就被关掉了。那之后 after() 会抛
        # RuntimeError: main thread is not in main loop。此时已经没有界面
        # 需要更新，安静收摊，不要把异常丢给线程顶层。
        if not self.alive:
            return
        try:
            self.after(0, self._finish, result, error, done)
        except RuntimeError:
            pass

    def _finish(self, result, error, done) -> None:
        self._set_busy(False)
        if error is not None:
            self._cancel_repair_retry()
            # SystemExit() 之类可能没有消息，退回类名，别弹个空对话框。
            message = str(error) or error.__class__.__name__
            self.last_state = "error"
            self.status_var.set("操作失败")
            self.detail_var.set(message)
            self.ip_var.set("未确认")
            self.wifi_var.set((self.cfg.get("wifi_ssid") or self.cfg.get("wifi_profile") or "-") + "（状态未确认）")
            self._draw_status("offline")
            messagebox.showerror("校园网重连", message, parent=self)
            return
        if done:
            done(result)

    def _on_close(self) -> None:
        # 先落标志再拆窗口: 飞行中的后台线程靠它判断还有没有界面可更新。
        self.alive = False
        self._cancel_repair_retry()
        if self.startup_after is not None:
            self.after_cancel(self.startup_after)
            self.startup_after = None
        self.destroy()

    def refresh(self) -> None:
        self._run(lambda: srun.health(self.cfg), self._show_health)

    def _show_health(self, health) -> None:
        state = health["state"]
        self.last_state = state
        labels = {"online": "网络正常", "stale": "需要修复", "offline": "未认证", "waiting": "等待网络恢复"}
        details = {
            "online": "目标校园网链路的真实外网探测通过。",
            "stale": "认证门户显示在线，但真实外网不可用。",
            "offline": "校园网门户可达，但尚未认证。",
            "waiting": health.get("detail") or "校园网链路暂不可达，恢复后再检查认证。",
        }
        self.status_var.set(labels[state])
        self.detail_var.set(details[state])
        self.account_var.set(self.cfg.get("username") or "未设置")
        self.ip_var.set(health.get("ip_local") or health.get("ip_portal") or "-")
        # 这两行的值来自配置，而配置是会变的: login() 会写回 ac_id，
        # load_config() 会补全账号名，用户也可能刚在"设置账号"里改过。
        # 所以每次刷新都重设，不能只在建界面时赋一次。
        self.host_var.set(self.cfg.get("host") or "-")
        target_wifi = self.cfg.get("wifi_ssid") or self.cfg.get("wifi_profile") or "-"
        current_wifi = (health.get("wifi_current") or "").strip()
        if health.get("wifi_ok"):
            wifi_text = "%s（已连接）" % target_wifi
        elif current_wifi and current_wifi != target_wifi:
            wifi_text = "%s（当前连着 %s）" % (target_wifi, current_wifi)
        else:
            wifi_text = "%s（未连接）" % target_wifi
        self.wifi_var.set(wifi_text)
        self._draw_status(state)

    def _draw_status(self, state: str) -> None:
        self.status_dot.delete("all")
        color = COLORS.get(state, COLORS["offline"])
        self.status_dot.create_oval(3, 3, 19, 19, fill=color, outline=color)

    def login(self, allow_switch: bool = True) -> None:
        if self.busy:
            return
        self._cancel_repair_retry()

        def operation():
            if allow_switch:
                srun.ensure_wifi_profile_auto(self.cfg)
            current = srun.health(self.cfg)
            if current["state"] == "waiting":
                # 用户主动点修复时允许在目标 Wi-Fi 可见的前提下切回目标网络；
                # 后续等待重试 (allow_switch=False) 不再切离用户新切过去的其他网络。
                acted, note = srun.wlan_recover(self.cfg, force=True, allow_switch=allow_switch)
                if acted:
                    current = srun.health(self.cfg)
                if current["state"] == "waiting" and note:
                    current["note"] = note
            if current["state"] in ("online", "waiting"):
                return current
            return srun.repair(self.cfg, srun.read_password(), current=current)

        self._run(operation, self._login_done)

    def _cancel_repair_retry(self) -> None:
        if self.repair_after is not None:
            self.after_cancel(self.repair_after)
            self.repair_after = None

    def _retry_repair(self) -> None:
        self.repair_after = None
        if not self.alive:
            return
        if self.busy:
            self.repair_after = self.after(max(1000, int(self.cfg["interval"] * 1000)), self._retry_repair)
            return
        self.login(allow_switch=False)

    def _login_done(self, current) -> None:
        self._show_health(current)
        if current["state"] == "waiting":
            reason = current.get("detail") or "链路暂不可达。"
            if current.get("note"):
                reason = "%s；%s" % (current["note"].rstrip("。；"), reason)
            self.detail_var.set(reason.rstrip("。；") + "。网络恢复后继续修复，关闭窗口停止等待。")
            self.repair_after = self.after(max(1000, int(self.cfg["interval"] * 1000)), self._retry_repair)
            return
        response = current.get("result")
        if response and not srun.login_accepted(response):
            messagebox.showerror("登录失败", response.get("error_msg") or response.get("error") or "登录失败", parent=self)

    def start_daemon(self) -> None:
        def operation():
            srun.stop_daemon()
            subprocess.Popen(
                [str(WSCRIPT), str(HERE / "daemon.vbs")],
                creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0x08000000),
            )
            # VBS 把 pythonw 拉起来就退出了，它的退出码说明不了守护活没活。
            # 守护读到密码后才占单实例互斥量，等到互斥量有持有者才算真启动。
            for _ in range(30):
                time.sleep(0.2)
                if srun.daemon_running():
                    return True
            raise RuntimeError("守护没有启动，详见日志: %s" % srun.LOG_PATH)

        self._run(operation, lambda _: self.refresh())

    def stop_daemon(self) -> None:
        self._run(srun.stop_daemon, lambda _: self.refresh())

    def credentials(self) -> None:
        dialog = tk.Toplevel(self)
        dialog.title("设置账号")
        dialog.configure(bg=COLORS["window"])
        dialog.resizable(False, False)
        dialog.transient(self)
        dialog.grab_set()
        frame = ttk.Frame(dialog, padding=20)
        frame.pack(fill="both", expand=True)
        ttk.Label(frame, text="账号").grid(row=0, column=0, sticky="w", padx=(0, 12), pady=6)
        user_var = tk.StringVar(value=self.cfg.get("username", ""))
        ttk.Entry(frame, textvariable=user_var, width=32).grid(row=0, column=1, pady=6)
        ttk.Label(frame, text="密码").grid(row=1, column=0, sticky="w", pady=6)
        pass_var = tk.StringVar()
        ttk.Entry(frame, textvariable=pass_var, show="*", width=32).grid(row=1, column=1, pady=6)
        buttons = ttk.Frame(frame)
        buttons.grid(row=2, column=0, columnspan=2, sticky="e", pady=(14, 0))

        def save():
            username = user_var.get().strip()
            password = pass_var.get()
            if not username or not password:
                messagebox.showwarning("设置账号", "账号和密码不能为空。", parent=dialog)
                return
            self.cfg["username"] = username
            srun.save_config(self.cfg)
            srun.write_password(password)
            dialog.destroy()
            self.refresh()

        ttk.Button(buttons, text="取消", command=dialog.destroy).pack(side="right")
        ttk.Button(buttons, text="保存", style="Accent.TButton", command=save).pack(side="right", padx=(0, 8))
        dialog.bind("<Return>", lambda _: save())
        dialog.bind("<Escape>", lambda _: dialog.destroy())

    def view_log(self) -> None:
        dialog = tk.Toplevel(self)
        dialog.title("校园网日志")
        dialog.geometry("760x420")
        dialog.configure(bg=COLORS["window"])
        dialog.columnconfigure(0, weight=1)
        dialog.rowconfigure(1, weight=1)
        toolbar = ttk.Frame(dialog)
        toolbar.grid(row=0, column=0, sticky="ew", padx=14, pady=12)
        toolbar.columnconfigure(1, weight=1)
        ttk.Label(toolbar, text="筛选日志").grid(row=0, column=0, padx=(0, 10))
        keyword = tk.StringVar(dialog)
        entry = ttk.Entry(toolbar, textvariable=keyword, width=12)
        entry.grid(row=0, column=1, sticky="ew")
        clear = ttk.Button(toolbar, text="清空筛选", command=lambda: keyword.set(""))
        clear.grid(row=0, column=2, padx=(8, 0))

        view = ttk.Frame(dialog, style="Panel.TFrame")
        view.grid(row=1, column=0, sticky="nsew", padx=14)
        text = tk.Text(view, bg=COLORS["panel"], fg=COLORS["text"], font=("Microsoft YaHei UI", 10),
                       relief="flat", wrap="char", padx=12, pady=10, spacing3=4, state="disabled")
        scroll = ttk.Scrollbar(view, orient="vertical", command=text.yview)
        following = True

        def update_scroll(first, last):
            nonlocal following
            following = float(last) >= 1
            scroll.set(first, last)

        def reflow(_event):
            if following:
                text.after_idle(text.see, "end")

        text.configure(yscrollcommand=update_scroll)
        text.bind("<Configure>", reflow)
        scroll.pack(side="right", fill="y")
        text.pack(fill="both", expand=True)
        bar = ttk.Frame(dialog)
        bar.grid(row=2, column=0, sticky="ew", padx=14, pady=12)
        summary = ttk.Label(bar, style="Muted.TLabel")
        summary.pack(side="left")
        ttk.Button(bar, text="关闭", command=dialog.destroy).pack(side="right")
        latest = ttk.Button(bar, text="查看最新", command=lambda: text.see("end"))
        latest.pack(side="right", padx=(0, 8))

        lines = []
        error = ""

        def render(*_, refresh=False):
            query = keyword.get().strip().casefold()
            clear.configure(state="normal" if keyword.get() else "disabled")
            matches = [line for line in lines if query in line.casefold()] if query else lines
            latest.configure(state="normal" if matches else "disabled")
            if error:
                message = error
                summary.configure(text="读取失败")
            elif not lines:
                message = "暂无日志。守护产生日志后，点击「刷新」查看。"
                summary.configure(text="暂无日志")
            else:
                message = "\n".join(matches) if matches else "没有匹配的日志。请更换关键词或清空筛选。"
                summary.configure(text=f"匹配 {len(matches)} / {len(lines)} 行" if query else f"共 {len(lines)} 行")
            # 查看旧记录时刷新不跳到末尾；跟随最新记录时继续跟随。
            anchor = text.index("@0,0") if refresh and not following else None
            text.configure(state="normal")
            text.delete("1.0", "end")
            text.insert("1.0", message)
            text.configure(state="disabled")
            if anchor:
                text.yview(anchor)
            else:
                text.after_idle(text.see, "end")

        def load():
            nonlocal lines, error
            refresh = bool(lines)
            try:
                content = srun.LOG_PATH.read_text(encoding="utf-8", errors="replace")
            except FileNotFoundError:
                content = ""
            except OSError as exc:
                lines, error = [], f"无法读取日志：{exc}"
                render()
                return
            lines, error = content[-30000:].splitlines(), ""
            render(refresh=refresh)

        def select_filter(_event):
            entry.focus_set()
            entry.selection_range(0, "end")
            return "break"

        ttk.Button(toolbar, text="刷新", command=load).grid(row=0, column=3, padx=(8, 0))
        keyword.trace_add("write", render)
        dialog.bind("<Control-f>", select_filter)
        dialog.bind("<Escape>", lambda _: keyword.set("") if keyword.get() else dialog.destroy())
        dialog.update_idletasks()
        dialog.minsize(max(420, toolbar.winfo_reqwidth() + 28), 240)
        load()


if __name__ == "__main__":
    CampusNetApp().mainloop()
