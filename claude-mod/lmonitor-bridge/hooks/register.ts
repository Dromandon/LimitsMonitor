import type { Register, EngineInterface } from 'claude-code'

// Writes the session's rate-limit windows to %LOCALAPPDATA%\LMonitor\claude-usage.json,
// the file the LMonitor tray app reads. In the terminal CLI the statusLine hook
// (LMonitor.exe --statusline) writes the same file; the desktop Code tab runs no
// statusLine, so this mod does it there.
//
// Note: the engine only lets `$` be passed to functions declared at the top level
// of the file, so every helper that takes `$` lives out here.

type Limit = { kind: string; percentUsed: number; resetsAt?: string }

function pick(limits: readonly Limit[], kind: string) {
  const l = limits.find(x => x.kind === kind)
  return l ? { usedPercentage: l.percentUsed, resetsAt: l.resetsAt ?? null } : null
}

async function writeLimits($: EngineInterface, limits: readonly Limit[]): Promise<void> {
  if (limits.length === 0) return
  // %USERPROFILE%\.lmonitor, not AppData: Claude Desktop is an MSIX package, so its writes into
  // AppData are redirected to the package's private LocalCache, where the tray app can't see them.
  const home = await $.env.get('USERPROFILE')
  if (!home) return
  const dir = `${home}\\.lmonitor`
  const payload = {
    recordedAt: Date.now() / 1000,
    model: 'Claude',
    source: 'lmonitor-bridge',
    fiveHour: pick(limits, 'five_hour'),
    sevenDay: pick(limits, 'seven_day'),
  }
  await $.fs.write(`${dir}\\claude-usage.json`, JSON.stringify(payload))
}

async function onMeasure($: EngineInterface, limits: readonly Limit[]): Promise<void> {
  try { await writeLimits($, limits) } catch { /* never disturb the session */ }
}

async function onStart($: EngineInterface): Promise<void> {
  try { await writeLimits($, (await $.session.usage()).rateLimits) } catch { }
}

export const register: Register = on => {
  on('session.measure', async ($, e, next) => {
    if (e.changed.includes('rateLimits')) await onMeasure($, e.rateLimits)
    return next(e)
  })

  on('session.start', async ($, e, next) => {
    await onStart($)
    return next(e)
  })
}
