// 只看当前客户端列出的会话和程序自己的 OSC 7501 根记录。
// 地址只在本视图的内存里用于去重，不读取终端文字或向别的主机查询。
export class PendingSessions {
  previous = new Map();
  connected = new Set();

  update(agents, terminals, machines, now) {
    const connected = new Set(machines.filter(m => m.layout === "ready").map(m => m.name));
    const live = new Map(terminals.filter(t => t.state === "live").map(t => [t.address, t]));
    const current = new Map();
    let latest = 0;
    for (const { address, status, since } of agents) {
      if (!address || status !== "blocked" || current.has(address)) continue;
      const slash = address.indexOf("/");
      const machine = slash < 0 ? null : address.slice(0, slash);
      if (!connected.has(machine)) continue;
      const terminal = live.get(address);
      const report = terminal?.report;
      if (report?.state !== "blocked" || (report.kind !== "question" && report.kind !== "permission")) continue;
      const stamp = terminal.status_ms ?? since;
      if (!Number.isSafeInteger(stamp) || stamp <= 0) continue;

      // 初次连接时建立基线。接入前已经存在的等待计入数量，不补发提醒。
      const old = this.previous.get(address);
      let event = 0;
      if (old?.stamp === stamp && old.kind === report.kind) event = old.event;
      else if (this.connected.has(machine)) event = now;
      current.set(address, { stamp, kind: report.kind, event });
      latest = Math.max(latest, event);
    }
    this.connected = connected;
    this.previous = current;
    return { count: current.size, latest };
  }
}
