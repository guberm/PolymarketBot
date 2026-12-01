'use strict'
const { app, BrowserWindow, ipcMain, dialog, shell, clipboard, screen } = require('electron')
const path = require('path')
const fs = require('fs')
const { spawn, execFileSync } = require('child_process')
const { readLastLines } = require('./tail-lines')
const { buildHistoryPoint, buildBotEnvironment, buildVpnLaunch, connectionMode, parseProcessLogChunk, toWslPath } = require('./dashboard-model')

// ── State ─────────────────────────────────────────────────────────────────
let mainWindow = null
let botProcess = null
let activeVpn = null
let watchers = {}

// ── Data directory ────────────────────────────────────────────────────────
function findDataDir() {
  const candidates = [
    path.join(__dirname, '..', 'data'),
    path.join(app.getPath('userData'), 'data'),
  ]
  for (const d of candidates) {
    if (fs.existsSync(d)) return path.resolve(d)
  }
  return path.resolve(path.join(__dirname, '..', 'data'))
}

let dataDir = '' // set after app ready

function getBotRoot() {
  return path.dirname(dataDir)
}

function getConfigPath() {
  return path.join(getBotRoot(), 'polymarket_bot_config.json')
}

// ── Window ────────────────────────────────────────────────────────────────
function clampToWorkArea() {
  // resolution change: keep the window fully inside the screen work area
  if (!mainWindow || mainWindow.isDestroyed()) return
  const wa = screen.getDisplayMatching(mainWindow.getBounds()).workArea
  const b = mainWindow.getBounds()
  const w = Math.min(b.width, wa.width), h = Math.min(b.height, wa.height)
  const x = Math.min(Math.max(b.x, wa.x), wa.x + wa.width - w)
  const y = Math.min(Math.max(b.y, wa.y), wa.y + wa.height - h)
  mainWindow.setBounds({ x, y, width: w, height: h })
}

function createWindow() {
  const iconPath = path.join(__dirname, 'icon.png')
  mainWindow = new BrowserWindow({
    width: 1680,
    height: 980,
    minWidth: 1280,
    minHeight: 720,
    webPreferences: {
      preload: path.join(__dirname, 'preload.js'),
      contextIsolation: true,
      nodeIntegration: false,
      sandbox: true,
      spellcheck: false,
    },
    title: 'Polymarket Bot Dashboard',
    backgroundColor: '#0a0e1a',
    icon: require('fs').existsSync(iconPath) ? iconPath : undefined,
    show: false,
    autoHideMenuBar: true,
  })
  clampToWorkArea()
  screen.on('display-metrics-changed', clampToWorkArea)
  mainWindow.loadFile(path.join(__dirname, 'index.html'))
  mainWindow.webContents.setWindowOpenHandler(() => ({ action: 'deny' }))
  mainWindow.webContents.on('will-navigate', (event, url) => {
    if (!url.startsWith('file:')) event.preventDefault()
  })
  mainWindow.webContents.session.setPermissionRequestHandler((_, __, callback) => callback(false))
  mainWindow.once('ready-to-show', () => mainWindow.show())
  mainWindow.on('closed', () => { mainWindow = null })
}

// ── File watcher ──────────────────────────────────────────────────────────
const watchDebounce = {}
function setupFileWatcher() {
  Object.values(watchers).forEach(w => { try { w.close() } catch {} })
  watchers = {}

  for (const file of ['portfolio.json', 'trades.jsonl', 'bot.log', 'estimates.jsonl', 'pending-orders.json']) {
    const full = path.join(dataDir, file)
    const dir = path.dirname(full)
    if (!fs.existsSync(dir)) continue
    // Watch the directory so we catch newly created files too
    try {
      watchers[file] = fs.watch(dir, { persistent: false }, (evt, name) => {
        // On Windows, name can be null — fall back to watching any change in dir
        if ((name === null || name === file) && mainWindow) {
          clearTimeout(watchDebounce[file])
          watchDebounce[file] = setTimeout(() => {
            mainWindow.webContents.send('file-changed', file)
          }, 300)
        }
      })
    } catch {}
  }
}

// ── Safe JSON file read ───────────────────────────────────────────────────
function readJson(file) {
  try { return JSON.parse(fs.readFileSync(file, 'utf8')) } catch { return null }
}

function readLines(file, n) {
  try {
    return readLastLines(file, n).map(l => { try { return JSON.parse(l) } catch { return { level: 'INFO', message: l, timestamp: new Date().toISOString() } } })
  } catch { return [] }
}

function recordHistory(portfolio) {
  const point = buildHistoryPoint(portfolio)
  if (!point) return
  const file = path.join(dataDir, 'dashboard-history.jsonl')
  const last = fs.existsSync(file) ? readLines(file, 1)[0] : null
  if (Number(last?.timestamp) === point.timestamp) return
  fs.mkdirSync(dataDir, { recursive: true })
  fs.appendFileSync(file, JSON.stringify(point) + '\n', 'utf8')
}

// ── IPC ───────────────────────────────────────────────────────────────────
function setupIPC() {
  ipcMain.handle('get-data-dir', () => dataDir)

  ipcMain.handle('set-data-dir', (_, newDir) => {
    dataDir = path.resolve(newDir)
    setupFileWatcher()
    return dataDir
  })

  ipcMain.handle('browse-data-dir', async () => {
    const r = await dialog.showOpenDialog(mainWindow, {
      properties: ['openDirectory'],
      title: 'Select bot data directory (e.g. polymarket_bot/data)',
    })
    if (!r.canceled && r.filePaths.length) {
      dataDir = r.filePaths[0]
      setupFileWatcher()
      return dataDir
    }
    return null
  })

  ipcMain.handle('read-portfolio', () => {
    const f = path.join(dataDir, 'portfolio.json')
    if (!fs.existsSync(f)) return null
    const value = readJson(f)
    if (value) recordHistory(value)
    return value
  })

  ipcMain.handle('read-trades', () => {
    const f = path.join(dataDir, 'trades.jsonl')
    if (!fs.existsSync(f)) return []
    return readLines(f, 2000)
  })

  ipcMain.handle('read-logs', (_, n = 200) => {
    const f = path.join(dataDir, 'bot.log')
    if (!fs.existsSync(f)) return []
    return readLines(f, n)
  })

  ipcMain.handle('read-estimates', () => {
    const f = path.join(dataDir, 'estimates.jsonl')
    return fs.existsSync(f) ? readLines(f, 2000) : []
  })

  ipcMain.handle('read-pending-orders', () => {
    const f = path.join(dataDir, 'pending-orders.json')
    const value = fs.existsSync(f) ? readJson(f) : null
    return value && typeof value === 'object' && !Array.isArray(value) ? Object.values(value) : []
  })

  ipcMain.handle('read-equity-history', () => {
    const f = path.join(dataDir, 'dashboard-history.jsonl')
    return fs.existsSync(f) ? readLines(f, 2000) : []
  })

  // ── Config ───────────────────────────────────────────────────────────
  ipcMain.handle('read-config', () => {
    const f = getConfigPath()
    if (!fs.existsSync(f)) return {}
    return readJson(f) || {}
  })

  ipcMain.handle('write-config', (_, cfg) => {
    const f = getConfigPath()
    fs.writeFileSync(f, JSON.stringify(cfg, null, 2), 'utf8')
    return true
  })

  // ── AI model listing ────────────────────────────────────────────────
  ipcMain.handle('fetch-ai-models', async (_, { provider, apiKey, host, deployment, apiVersion }) => {
    try {
      if (provider === 'anthropic') {
        return { models: [
          { id: 'claude-opus-4-6',             name: 'Claude Opus 4.6' },
          { id: 'claude-sonnet-4-6',           name: 'Claude Sonnet 4.6' },
          { id: 'claude-sonnet-4-20250514',    name: 'Claude Sonnet 4 (2025-05-14)' },
          { id: 'claude-haiku-4-5-20251001',   name: 'Claude Haiku 4.5' },
          { id: 'claude-3-7-sonnet-20250219',  name: 'Claude 3.7 Sonnet' },
          { id: 'claude-3-5-sonnet-20241022',  name: 'Claude 3.5 Sonnet' },
          { id: 'claude-3-5-haiku-20241022',   name: 'Claude 3.5 Haiku' },
          { id: 'claude-3-opus-20240229',      name: 'Claude 3 Opus' },
        ]}
      }

      if (provider === 'openai') {
        const baseHost = (host || 'https://api.openai.com').replace(/\/$/, '')
        const resp = await fetch(`${baseHost}/v1/models`, {
          headers: { Authorization: `Bearer ${apiKey}` }
        })
        if (!resp.ok) return { error: `HTTP ${resp.status}` }
        const data = await resp.json()
        const models = (data.data || [])
          .filter(m => /^(gpt|o1|o3|o4)/.test(m.id))
          .sort((a, b) => (b.created || 0) - (a.created || 0))
          .map(m => ({ id: m.id, name: m.id }))
        return { models }
      }

      if (provider === 'gemini') {
        const resp = await fetch(
          `https://generativelanguage.googleapis.com/v1beta/models?key=${apiKey}&pageSize=100`
        )
        if (!resp.ok) return { error: `HTTP ${resp.status}` }
        const data = await resp.json()
        const models = (data.models || [])
          .filter(m => m.supportedGenerationMethods?.includes('generateContent'))
          .map(m => ({ id: m.name.replace('models/', ''), name: m.displayName || m.name.replace('models/', '') }))
          .sort((a, b) => a.name.localeCompare(b.name))
        return { models }
      }

      if (provider === 'openrouter') {
        const resp = await fetch('https://openrouter.ai/api/v1/models', {
          headers: { Authorization: `Bearer ${apiKey}` }
        })
        if (!resp.ok) return { error: `HTTP ${resp.status}` }
        const data = await resp.json()
        const models = (data.data || [])
          .map(m => ({ id: m.id, name: m.name || m.id }))
          .sort((a, b) => a.name.localeCompare(b.name))
        return { models }
      }

      if (provider === 'azure_openai') {
        const endpoint = (host || '').replace(/\/$/, '')
        const version = apiVersion || '2024-02-01'
        const resp = await fetch(`${endpoint}/openai/deployments?api-version=${version}`, {
          headers: { 'api-key': apiKey }
        })
        if (!resp.ok) return { error: `HTTP ${resp.status}` }
        const data = await resp.json()
        const models = (data.value || [])
          .map(d => ({ id: d.id, name: `${d.id} (${d.properties?.model?.name || 'deployment'})` }))
        return { models }
      }

      return { error: `Unknown provider: ${provider}` }
    } catch (e) {
      return { error: e.message }
    }
  })

  // ── Bot process ───────────────────────────────────────────────────────
  ipcMain.handle('bot-status', () => ({
    running: botProcess !== null && !botProcess.killed,
    pid: botProcess?.pid ?? null,
  }))

  ipcMain.handle('start-bot', (_, opts = {}) => {
    if (botProcess && !botProcess.killed) return { error: 'Already running' }

    const root = getBotRoot()
    let cmd, args, cwd, useShell = true
    let botEnv
    let network
    const config = readJson(getConfigPath()) || {}
    try {
      botEnv = buildBotEnvironment({
        ...process.env,
        CONFIG_FILE: getConfigPath(),
        DATA_DIR: dataDir,
      }, config)
      network = connectionMode(config)
    } catch (e) {
      return { error: e.message }
    }

    if (network === 'wireguard' || network === 'openvpn') {
      const launch = buildVpnLaunch({
        distro: config.vpn_wsl_distro || 'Ubuntu',
        scriptPath: path.join(__dirname, 'vpn-runner.sh'),
        configPath: getConfigPath(), dataDir, root,
        mode: opts.mode, verbose: opts.verbose, console: opts.console,
      })
      ;({ cmd, args, cwd, useShell } = launch)
      activeVpn = { distro: config.vpn_wsl_distro || 'Ubuntu', scriptPath: path.join(__dirname, 'vpn-runner.sh') }
    } else if (opts.mode === 'dotnet') {
      const watchdogExe = 'C:\\Users\\michael.guber\\Desktop\\my repos\\polymarket_bot\\scripts\\WatchdogWin\\bin\\Release\\net8.0\\win-x64\\publish\\PMBWatchdog.exe'
      // watchdog_enabled in the bot config makes the watchdog optional:
      // false → the dashboard spawns the bot directly below, no guardian.
      let watchdogOn = true
      try { watchdogOn = JSON.parse(fs.readFileSync(path.join(root, 'polymarket_bot_config.json'), 'utf8')).watchdog_enabled !== false } catch {}
      if (watchdogOn) {
      // Native launch: spawn the watchdog exe directly (scheduled-task /Run is
      // account-bound and fails with Access denied from another user session).
      // The watchdog itself checks dotnet: alive → it just waits; dead → starts
      // the bot detached (proxy env composed from polymarket_bot_config.json)
      // and auto-restarts it on death. The dashboard only views the log.
      try {
        spawn(watchdogExe, [], { detached: true, stdio: 'ignore' }).unref()
        return { pid: 0, native: true }
      } catch (e) {
        return { error: e.message }
      }
      }
      const projDir = path.join(root, 'dotnet', 'PolymarketBot')
      const extraArgs = []
      if (opts.verbose) extraArgs.push('--verbose')
      if (opts.console) extraArgs.push('--console')

      // Prefer running the pre-compiled binary directly to avoid recompilation
      // locking PolymarketBot.exe while a previous instance is still running.
      const exeCandidates = [
        path.join(projDir, 'bin', 'Release', 'net8.0', 'PolymarketBot.exe'),
        path.join(projDir, 'bin', 'Debug',   'net8.0', 'PolymarketBot.exe'),
      ]
      const existingExe = exeCandidates.find(p => fs.existsSync(p))

      if (existingExe) {
        cmd = existingExe
        args = extraArgs
        cwd = projDir
        useShell = false  // direct exe path — shell:true would split at spaces in path
      } else {
        // First-ever run — must compile. Pass extra args after '--'.
        cmd = 'dotnet'
        args = ['run', ...(extraArgs.length ? ['--', ...extraArgs] : [])]
        cwd = projDir
      }
    } else {
      cmd = process.platform === 'win32' ? 'python' : 'python3'
      args = ['main.py']
      if (opts.verbose) args.push('--verbose')
      if (opts.console) args.push('--console')
      cwd = path.join(root, 'python')
    }

    // Rotate previous bot.log → bot-TIMESTAMP.log so each session is isolated
    try {
      const logFile = path.join(dataDir, 'bot.log')
      if (fs.existsSync(logFile) && fs.statSync(logFile).size > 0) {
        const ts = new Date().toISOString().slice(0, 19).replace(/T/, '_').replace(/:/g, '-')
        fs.renameSync(logFile, path.join(dataDir, `bot-${ts}.log`))
      }
    } catch {}

    try {
      botProcess = spawn(cmd, args, {
        cwd,
        shell: useShell,
        env: botEnv,
      })

      const fwd = (level) => {
        let buffer = ''
        const forward = (data) => {
          const parsed = parseProcessLogChunk(buffer, data, level)
          buffer = parsed.remaining
          if (mainWindow) parsed.entries.forEach(entry => mainWindow.webContents.send('bot-output', entry))
        }
        forward.flush = () => { if (buffer) forward('\n') }
        return forward
      }
      const stdoutForwarder = fwd('INFO')
      const stderrForwarder = fwd('WARNING')
      botProcess.stdout?.on('data', stdoutForwarder)
      botProcess.stderr?.on('data', stderrForwarder)

      botProcess.on('close', code => {
        stdoutForwarder.flush()
        stderrForwarder.flush()
        botProcess = null
        activeVpn = null
        if (mainWindow) mainWindow.webContents.send('bot-stopped', { code })
      })

      return { pid: botProcess.pid }
    } catch (e) {
      botProcess = null
      activeVpn = null
      return { error: e.message }
    }
  })

  ipcMain.handle('stop-bot', async () => {
    if (!botProcess || botProcess.killed) return { error: 'Not running' }
    await stopBotProcess()
    return { ok: true }
  })

  ipcMain.handle('open-logs-dir', () => {
    shell.openPath(dataDir)
  })

  ipcMain.handle('copy-text', (_, text) => {
    clipboard.writeText(String(text ?? ''))
    return true
  })

  ipcMain.handle('browse-vpn-config', async () => {
    const r = await dialog.showOpenDialog(mainWindow, {
      properties: ['openFile'],
      title: 'Select WireGuard or OpenVPN configuration',
      filters: [
        { name: 'VPN configurations', extensions: ['conf', 'ovpn'] },
        { name: 'All files', extensions: ['*'] },
      ],
    })
    return !r.canceled && r.filePaths.length ? r.filePaths[0] : null
  })

  // ── UI settings (persisted to file) ──────────────────────────────────
  function settingsPath() {
    return path.join(path.dirname(getConfigPath()), 'dashboard-settings.json')
  }
  ipcMain.handle('read-settings', () => {
    try {
      const f = settingsPath()
      if (fs.existsSync(f)) return JSON.parse(fs.readFileSync(f, 'utf8'))
    } catch {}
    return {}
  })
  ipcMain.handle('write-settings', (_, data) => {
    try { fs.writeFileSync(settingsPath(), JSON.stringify(data, null, 2), 'utf8') } catch {}
  })

  ipcMain.handle('save-file', async (_, { content, defaultName }) => {
    const r = await dialog.showSaveDialog(mainWindow, {
      defaultPath: defaultName,
      filters: [
        { name: 'Log Files', extensions: ['txt', 'log'] },
        { name: 'All Files', extensions: ['*'] },
      ],
    })
    if (!r.canceled && r.filePath) {
      fs.writeFileSync(r.filePath, content, 'utf8')
      return { ok: true }
    }
    return { ok: false }
  })
}

function stopBotProcess() {
  // Native stop: end the watchdog task (so it does not revive the bot), then
  // kill any running bot processes.
  try { execFileSync('schtasks', ['/End', '/TN', 'PMBWatchdogExe'], { encoding: 'utf8' }) } catch {}
  try { execFileSync('taskkill', ['/F', '/IM', 'dotnet.exe'], { encoding: 'utf8' }) } catch {}
  botProcess = null
  if (!botProcess || botProcess.killed) return Promise.resolve()
  if (!activeVpn) {
    botProcess.kill('SIGTERM')
    setTimeout(() => { if (botProcess && !botProcess.killed) botProcess.kill('SIGKILL') }, 3000)
    return Promise.resolve()
  }
  const vpn = activeVpn
  activeVpn = null
  return new Promise(resolve => {
    const stopArgs = ['bash', toWslPath(vpn.scriptPath), '--stop']
    if (dataDir) stopArgs.push('--data', toWslPath(dataDir))
    const stopper = spawn('wsl.exe', [
      '-d', vpn.distro, '-u', 'root', '--', ...stopArgs,
    ], { shell: false, stdio: 'ignore' })
    const timer = setTimeout(() => { stopper.kill(); resolve() }, 10000)
    stopper.on('error', () => { clearTimeout(timer); resolve() })
    stopper.on('close', () => { clearTimeout(timer); resolve() })
  }).finally(() => {
    if (botProcess && !botProcess.killed) botProcess.kill('SIGTERM')
  })
}

// ── App lifecycle ─────────────────────────────────────────────────────────
// ── pmb-native.out tail (native launches write here, not through spawn) ──
let nativeLogPos = -1  // -1 = seed the panel with the file tail on the first tick
let nativeLogBuffer = ''
setInterval(() => {
  try {
    const file = 'C:\\Users\\Public\\pmb-native.out' 
    if (!fs.existsSync(file)) return
    const size = fs.statSync(file).size
    if (nativeLogPos < 0) {
      // First tick: show only the recent tail — the file holds every past run.
      try { readLastLines(file, 50).forEach(l => {
        // bot.log JSON records must not leak into the native console feed —
        // they belong to the bot.log pipeline and would show stale ghosts.
        if (l.startsWith('{"timestamp"')) return
        let entry
        try {
          const p = JSON.parse(l)
          if (p && typeof p === 'object' && p.message !== undefined)
            entry = { timestamp: p.timestamp || new Date().toISOString(), level: p.level || 'INFO', message: String(p.message) }
        } catch {}
        if (!entry) entry = { level: 'INFO', message: l, timestamp: new Date().toISOString() }
        if (mainWindow) mainWindow.webContents.send('bot-output', entry)
      }) } catch {}
      nativeLogPos = size
      return
    }
    let fh
    try { fh = fs.openSync(file, 'r') } catch { return }
    try {
      if (size < nativeLogPos) { nativeLogPos = 0; nativeLogBuffer = '' }  // truncated/restarted
      const toRead = Math.min(size - nativeLogPos, 200_000)
      if (toRead <= 0) return
      const chunk = Buffer.alloc(toRead)
      const read = fs.readSync(fh, chunk, 0, toRead, nativeLogPos)
      nativeLogPos += read
      const text = chunk.toString('utf8').replace(/\0/g, '')
      if (!text) return
      const parsed = parseProcessLogChunk(nativeLogBuffer, text, 'INFO')
      nativeLogBuffer = parsed.remaining
      // skip bot.log JSON records that a redirect may have dropped in here
      const entries = parsed.entries.filter(e => !String(e.message).startsWith('{"timestamp"'))
      if (mainWindow) entries.forEach(entry => mainWindow.webContents.send('bot-output', entry))
    } finally { fs.closeSync(fh) }
  } catch { /* file held mid-write - next tick retries */ }
}, 2000)

app.whenReady().then(() => {
  dataDir = findDataDir()
  createWindow()
  setupIPC()
  setTimeout(setupFileWatcher, 800)
  app.on('activate', () => {
    if (BrowserWindow.getAllWindows().length === 0) createWindow()
  })
})

app.on('window-all-closed', async () => {
  await stopBotProcess()
  if (process.platform !== 'darwin') app.quit()
})
