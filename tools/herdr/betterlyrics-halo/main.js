import { View, div } from "gpui-kit";
import { agents, appHome, checking, machines, readTextFile, terminals, theme, writeTextFile } from "herdr";
import { PendingSessions } from "./waits.js";

export default class HaloReminders extends View {
  init(_props, cx) {
    this.sessions = new PendingSessions();
    this.path = appHome() + "/data/betterlyrics-halo.json";
    if (checking()) return;
    // 布局暂时隐藏时视图可能不重绘。续期前重查状态，避免一直保留已处理的等待。
    cx.timer.every(2000, c => {
      if (this.closed) return;
      if (this.refresh()) c.notify();
      else if (!this.current.count && !this.failed && Date.now() - this.writtenAt < 30000) return;
      this.publish(c);
    });
  }

  refresh() {
    const visible = agents();
    const live = visible.some(a => a.status === "blocked") ? terminals() : [];
    const next = this.sessions.update(visible, live, machines(), Date.now());
    if (this.current?.count === next.count && this.current.latest === next.latest) return false;
    this.current = next;
    return true;
  }

  render(cx) {
    if (this.refresh() && !checking()) this.publish(cx);
    const next = this.current;
    const t = theme();
    const label = this.failed ? "BetterLyrics · 无法更新本机提醒" : `BetterLyrics · 等待回答或批准 ${next.count}`;
    return div().size_full().flex().items_center().px(10).bg(t.chrome).text_size(12)
      .text_color(this.failed || next.count ? t.foreground : t.muted).child(label);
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
          await writeTextFile(this.path, JSON.stringify({ version: 1, at, ...sent }), before);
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
