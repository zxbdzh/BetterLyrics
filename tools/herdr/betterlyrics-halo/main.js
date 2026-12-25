import { View, div } from "gpui-kit";
import { agents, appHome, checking, machines, readTextFile, terminals, theme, writeTextFile } from "herdr";
import { PendingSessions, signal } from "./waits.js";

export default class HaloReminders extends View {
  init(_props, cx) {
    this.sessions = new PendingSessions();
    this.path = appHome() + "/data/betterlyrics-halo.json";
    if (checking()) return;
    this.consent = appHome() + "/data/betterlyrics-halo-phase.txt";
    this.saving = true;
    cx.spawn(async c => {
      try {
        this.remembered = await readTextFile(this.consent) === "always";
        this.extended = this.remembered;
      } catch { this.consentError = "未读取到共享设置，请重试停止共享"; }
      finally {
        this.saving = false;
        if (!this.closed) c.notify();
      }
    });
    // 布局暂时隐藏时视图可能不重绘。续期前重查状态，避免一直保留已处理的等待。
    cx.timer.every(2000, c => {
      if (this.closed) return;
      if (this.refresh()) c.notify();
      else if (!this.extended && !this.current.count && !this.failed && Date.now() - this.writtenAt < 30000) return;
      this.publish(c);
    });
  }

  share(mode, cx) {
    if (checking() || this.closed || this.saving) return;
    if (mode !== "always") {
      // 停用先撤回阶段读数，即使偏好文件暂时不可写也不继续共享。
      this.extended = mode === "once";
      this.refresh();
      this.publish(cx);
      cx.notify();
      if (!this.remembered && !this.consentError) return;
    }
    this.saving = true;
    cx.spawn(async c => {
      try {
        const before = await readTextFile(this.consent);
        await writeTextFile(this.consent, mode === "always" ? "always" : "off", before);
        this.remembered = this.extended = mode === "always";
        this.consentError = "";
        if (!this.closed && this.refresh()) this.publish(c);
      } catch {
        this.consentError = mode === "off" ? "本次已停止，撤销长期授权失败，请重试" : "未能保存共享设置";
      } finally {
        this.saving = false;
        if (!this.closed) c.notify();
      }
    });
  }
  refresh() {
    const visible = agents();
    const live = this.extended || visible.some(a => a.status === "blocked") ? terminals() : [];
    const now = Date.now(), connected = machines();
    const next = this.sessions.update(visible, live, connected, now);
    if (this.extended) next.signal = signal(visible, live, connected, now, next.count);
    if (this.current?.count === next.count && this.current.latest === next.latest && this.current.signal === next.signal) return false;
    this.current = next;
    return true;
  }

  render(cx) {
    if (this.refresh() && !checking()) this.publish(cx);
    const next = this.current;
    const t = theme();
    const label = this.consentError || (this.failed ? "BetterLyrics · 无法更新本机提醒" : `BetterLyrics · 等待回答或批准 ${next.count}`);
    const button = (id, title, mode) => div().id(id).px(10).child(title).on_click(() => this.share(mode, cx));
    return div().size_full().flex().items_center().px(10).bg(t.chrome).text_size(12)
      .text_color(this.failed || next.count ? t.foreground : t.muted).child(label)
      .child(button("halo-signal", this.extended || this.consentError ? "停止共享" : "本次共享任务阶段",
        this.extended || this.consentError ? "off" : "once"))
      .child(this.remembered ? div().child("持续共享中") : button("halo-remember", "一直共享任务阶段", "always"));
  }

  publish(cx) {
    if (this.writing || this.closed) return;
    this.writing = true;
    cx.spawn(async c => {
      const failed = this.failed;
      try {
        let sent;
        do {
          const before = await readTextFile(this.path);
          if (this.closed) return;
          sent = this.current;
          const at = Date.now();
          await writeTextFile(this.path, JSON.stringify({ version: sent.signal == null ? 1 : 2, at, ...sent }), before);
          this.writtenAt = at;
        } while (!this.closed && sent !== this.current);
        this.failed = false;
      } catch {
        this.failed = true;
      } finally {
        this.writing = false;
        if (!this.closed && failed !== this.failed) c.notify();
      }
    });
  }

  async close() {
    this.closed = true;
    if (checking() || !this.current) return;
    try {
      const before = await readTextFile(this.path);
      if (before != null) await writeTextFile(this.path, "{}", before);
    } catch { /* 退出时未能撤回的快照也会自动过期。 */ }
  }
}
