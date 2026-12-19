import { useEffect, useMemo, useRef, useState } from 'react'
import { api } from '../lib/api'
import type { BoardSpec, Catalog, DesignCheck, DeviceConfig, DeviceView, PartConfig, PartSpec, WorldView } from '../lib/types'
import { autoPins, flashConfirmations, has, newPartIdentity, repinForBoard, slug, suggestSupply, wiringErrorCount, type FlashConfirm } from '../lib/builder'
import { entityKindLabel, optionLabel } from '../lib/format'
import { roomOptionLabel } from '../lib/rooms'
import { ConfirmDialog } from './ConfirmDialog'
import { Issues } from './DeviceInspector'
import { CircuitPanel, DESIGN_TABS, type DesignTab } from './CircuitPanel'
import { SupplyPicker, type Supply } from './SupplyPicker'

const CATEGORY: Record<string, string> = { sensor: 'Sensors', light: 'Lights', actuator: 'Relays & actuators', input: 'Inputs', internal: 'Built in' }
const DRIVES = ['light', 'heater', 'pump', 'geyser', 'appliance']

export { autoPins, slug } from '../lib/builder'

export function DeviceBuilder({ catalog, world, device, roomId, onClose, onSaved }: {
  catalog: Catalog
  world: WorldView
  device?: DeviceView
  roomId?: string
  onClose: () => void
  onSaved: (id: string) => void
}) {
  const editing = !!device
  const [boardId, setBoardId] = useState(device?.config.board ?? 'esp32-c6')
  const board = catalog.boards.find((b) => b.id === boardId)!
  const [name, setName] = useState(device?.config.name ?? '')
  const [room, setRoom] = useState(device?.config.roomId ?? roomId ?? world.rooms[0]?.config.id ?? '')
  const [firmware, setFirmware] = useState(device?.config.firmware ?? board.firmwares[0])
  const [supply, setSupply] = useState<Supply>(device
    ? { supplyKind: device.config.supplyKind ?? 'usb', supplyVolts: device.config.supplyVolts ?? 5, supplyMa: device.config.supplyMa }
    : { supplyKind: 'usb', supplyVolts: 5, supplyMa: 2000 })
  const [tab, setTab] = useState<'checks' | DesignTab | 'yaml'>('checks')
  const [parts, setParts] = useState<PartConfig[]>(device?.config.parts ?? [])
  const [fresh, setFresh] = useState(false)
  const [check, setCheck] = useState<DesignCheck | null>(null)
  // The draft the current check was computed for: Flash only trusts a check of exactly what is on screen.
  const [checkedFor, setCheckedFor] = useState<string | null>(null)
  const [checking, setChecking] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const [saving, setSaving] = useState(false)
  const [picker, setPicker] = useState(false)
  const [boardPicked, setBoardPicked] = useState(false)
  // Confirmations still to answer before flashing, with their reasons frozen when Flash was pressed.
  const [confirms, setConfirms] = useState<FlashConfirm[]>([])
  const [confirmDiscard, setConfirmDiscard] = useState(false)

  // Unsaved changes: anything the user edited since the builder opened.
  const snapshot = JSON.stringify([boardId, name, room, firmware, supply, parts, fresh])
  const initial = useRef(snapshot)
  const dirty = snapshot !== initial.current
  const requestClose = () => { if (dirty) setConfirmDiscard(true); else onClose() }
  const closeRef = useRef(requestClose)
  closeRef.current = requestClose
  useEffect(() => {
    // ConfirmDialog listens in the capture phase and stops Escape, so this only fires with no dialog on top.
    const onKey = (e: KeyboardEvent) => { if (e.key === 'Escape') closeRef.current() }
    window.addEventListener('keydown', onKey)
    return () => window.removeEventListener('keydown', onKey)
  }, [])

  useEffect(() => { if (!board.firmwares.includes(firmware)) setFirmware(board.firmwares[0]) }, [board, firmware])

  const draft: Partial<DeviceConfig> = useMemo(() => ({
    id: device?.id ?? 'draft', name: name || 'New device', roomId: room, mac: device?.config.mac ?? '000000000000', board: boardId, firmware,
    parts: board.isProduct ? [] : parts, ...supply, powered: true, provisioned: true,
  }), [device, name, room, boardId, firmware, parts, supply, board.isProduct])

  const draftKey = JSON.stringify(draft)
  useEffect(() => {
    let live = true
    const t = setTimeout(() => api.check(draft).then((c) => { if (live) { setCheck(c); setCheckedFor(draftKey) } }).catch(() => {}), 200)
    return () => { live = false; clearTimeout(t) }
  }, [draft, draftKey])

  const addPart = (spec: PartSpec) => {
    const { id, name: partName } = newPartIdentity(spec, parts)
    const p: PartConfig = {
      id, part: spec.id, name: partName,
      pins: autoPins(board, spec, parts, catalog), options: { ...spec.defaultOptions }, drives: spec.interface === 'Relay' ? 'light' : null,
    }
    setParts([...parts, p])
    setPicker(false)
  }

  const update = (i: number, p: Partial<PartConfig>) => setParts(parts.map((x, n) => (n === i ? { ...x, ...p } : x)))

  const save = async () => {
    setSaving(true)
    setError(null)
    try {
      if (editing) {
        await api.updateDevice(device!.id, { name, roomId: room, parts, ...supply, firmware })
        onSaved(device!.id)
      } else {
        const d = await api.addDevice({ name, roomId: room, board: boardId, firmware, parts: board.isProduct ? undefined : parts, ...(board.isProduct ? {} : supply), provisioned: !fresh })
        onSaved(d.id)
      }
    } catch (e) {
      setError((e as Error).message)
    } finally {
      setSaving(false)
    }
  }

  const errors = wiringErrorCount(check)
  const suggested = board.isProduct ? null : suggestSupply(check, catalog.supplies, supply)
  const useSuggested = () => { if (suggested) setSupply({ supplyKind: suggested.kind, supplyVolts: suggested.volts, supplyMa: suggested.ma }) }
  const flash = async () => {
    // Decide on a check of the design as it is now: a pending or stale one is fetched again first.
    let current = check
    if (checkedFor !== draftKey || !current) {
      setChecking(true)
      try {
        current = await api.check(draft)
        setCheck(current)
        setCheckedFor(draftKey)
      } catch {
        current = null
      } finally {
        setChecking(false)
      }
    }
    const steps = flashConfirmations(current, board.isProduct)
    if (steps.length > 0) setConfirms(steps); else save()
  }
  const confirmNext = () => {
    const rest = confirms.slice(1)
    setConfirms(rest)
    if (rest.length === 0) save()
  }
  const ask = confirms[0]
  const groups = ['Dev boards', 'Raspberry Pi', 'Sonoff (Tasmota)'] as const
  const groupOf = (b: BoardSpec) => (b.isProduct ? groups[2] : b.family === 'rpi' ? groups[1] : groups[0])

  return (
    <div className="modal-backdrop" onClick={requestClose}>
      <div className="modal glass" role="dialog" aria-label={editing ? 'Rewire device' : 'Build a device'} onClick={(e) => e.stopPropagation()}>
        <div className="modal-head">
          <h2>{editing ? `Rewire ${device!.config.name}` : 'Build a device'}</h2>
          <button className="btn icon ghost" onClick={requestClose} aria-label="Close">✕</button>
        </div>
        <div className={`builder ${tab !== 'checks' && tab !== 'yaml' ? 'wide' : ''}`}>
          <section className="builder-boards">
            {groups.map((g) => (
              <div key={g}>
                <h4>{g}</h4>
                {catalog.boards.filter((b) => groupOf(b) === g).map((b) => (
                  <button key={b.id} className={`board-card ${b.id === boardId ? 'on' : ''}`} disabled={editing && b.isProduct !== board.isProduct}
                    aria-label={`${b.name}: ${b.summary}`} aria-pressed={b.id === boardId}
                    onClick={() => {
                      setBoardId(b.id)
                      setBoardPicked(true)
                      if (!b.isProduct) setParts((cur) => repinForBoard(b, cur, catalog))
                      if (b.family === 'rpi') setSupply({ supplyKind: 'usb', supplyVolts: 5.1, supplyMa: b.id === 'rpi-4' ? 3000 : 2500 })
                      else if (supply.supplyVolts === 5.1) setSupply({ supplyKind: 'usb', supplyVolts: 5, supplyMa: 2000 })
                    }}>
                    <strong>{b.name}</strong>
                    <span className="muted small">{b.summary}</span>
                    <span className="tags">{b.hasBle && <span className="tag">BLE</span>}{b.radio && <span className="tag">Thread/Zigbee</span>}<span className="tag">{b.pins.length || 'fixed'} pins</span></span>
                  </button>
                ))}
              </div>
            ))}
          </section>

          <section className="builder-main">
            <div className="row wrap">
              <label className="field grow"><span>Name</span><input value={name} placeholder="e.g. Study Climate" onChange={(e) => setName(e.target.value)} /></label>
              <label className="field"><span>Room</span>
                <select value={room} onChange={(e) => setRoom(e.target.value)}>{world.rooms.map((r) => <option key={r.config.id} value={r.config.id}>{roomOptionLabel(r.config)}</option>)}</select>
              </label>
              <label className="field"><span>Firmware</span>
                <select value={firmware} onChange={(e) => setFirmware(e.target.value)}>
                  {board.firmwares.map((f) => <option key={f} value={f}>{f === 'esphome' ? 'ESPHome' : f === 'tasmota' ? 'Tasmota' : 'HAS Pi agent'}</option>)}
                </select>
              </label>
              {!board.isProduct && (
                <SupplyPicker options={catalog.supplies} value={supply} onChange={setSupply} />
              )}
            </div>
            {!editing && (
              <label className="small check"><input type="checkbox" checked={fresh} onChange={(e) => setFresh(e.target.checked)} /> Fresh out of the box (no Wi-Fi yet, onboard it with Improv)</label>
            )}

            {!editing && boardPicked && !board.isProduct && parts.length === 0 && (
              <p className="hint first-steps" role="status"><span><strong>Next:</strong> add parts, then check power. {board.name} is selected; tap <em>＋ Add part</em> below, then watch the Checks tab for wiring and power problems.</span></p>
            )}
            {board.isProduct ? (
              <p className="hint">{board.name} is a finished product: its relay{board.id === 'sonoff-dual' ? 's' : ''}{board.id === 'sonoff-pow' ? ' and power meter' : ''} are built in and it runs Tasmota.</p>
            ) : (
              <>
                <div className="parts-head">
                  <h3>Parts on the breadboard</h3>
                  <button className="btn small primary" onClick={() => setPicker(!picker)}>＋ Add part</button>
                </div>
                {picker && (
                  <div className="part-picker">
                    {Object.entries(CATEGORY).map(([cat, label]) => (
                      <div key={cat}>
                        <h4>{label}</h4>
                        <div className="part-grid">
                          {catalog.parts.filter((p) => p.category === cat).map((p) => (
                            <button key={p.id} className="part-card" onClick={() => addPart(p)}>
                              <strong className="part-title" title={p.name}>{p.name}</strong>
                              <span className="muted small">{p.summary}</span>
                              <span className="tags"><span className="tag">{p.interface}</span><span className="tag">{p.supply}</span>{p.i2cAddress != null && <span className="tag">0x{p.i2cAddress.toString(16).toUpperCase()}</span>}</span>
                            </button>
                          ))}
                        </div>
                      </div>
                    ))}
                  </div>
                )}
                {parts.length === 0 && !picker && <p className="muted small">No parts yet. Add a sensor, LED strip or relay.</p>}
                {parts.map((p, i) => {
                  const spec = catalog.parts.find((s) => s.id === p.part)
                  if (!spec) return null
                  const partIssues = check?.issues.filter((x) => x.partId === p.id) ?? []
                  return (
                    <div key={i} className={`part-row ${partIssues.some((x) => x.level === 'error') ? 'has-error' : ''}`}>
                      <div className="part-row-head">
                        <input className="part-name" value={p.name} onChange={(e) => update(i, { name: e.target.value })} aria-label="Part name" />
                        <span className="muted small part-spec" title={spec.name}>{spec.name}</span>
                        <button className="btn icon ghost small" aria-label="Remove part" onClick={() => setParts(parts.filter((_, n) => n !== i))}>✕</button>
                      </div>
                      <div className="row wrap">
                        {spec.pinRoles.map((role) => (
                          <label key={role} className="field pin"><span>{role}</span>
                            <select value={p.pins[role] ?? ''} onChange={(e) => update(i, { pins: { ...p.pins, [role]: e.target.value } })}>
                              <option value="">—</option>
                              {board.pins.map((pin) => (
                                <option key={pin.name} value={pin.name} disabled={has(pin, 'Flash')}>
                                  {pin.name}{pin.note ? ` · ${pin.note}` : ''}
                                </option>
                              ))}
                            </select>
                          </label>
                        ))}
                        {Object.keys(spec.defaultOptions).concat(spec.interface === 'Relay' ? ['loadWatts'] : []).filter((k, n, a) => a.indexOf(k) === n).map((k) => (
                          <label key={k} className="field opt"><span>{optionLabel(k)}</span>
                            <input type="number" value={p.options[k] ?? spec.defaultOptions[k] ?? 0} onChange={(e) => update(i, { options: { ...p.options, [k]: +e.target.value } })} />
                          </label>
                        ))}
                        {spec.interface === 'Relay' && (
                          <label className="field"><span>Drives</span>
                            <select value={p.drives ?? 'appliance'} onChange={(e) => update(i, { drives: e.target.value })}>{DRIVES.map((d) => <option key={d}>{d}</option>)}</select>
                          </label>
                        )}
                      </div>
                      {spec.notes.length > 0 && <details className="notes small"><summary>Datasheet notes</summary><ul>{spec.notes.map((n) => <li key={n}>{n}</li>)}</ul></details>}
                    </div>
                  )
                })}
              </>
            )}
          </section>

          <section className="builder-check">
            <div className="tabs small" role="tablist">
              {([['checks', 'Checks'], ...DESIGN_TABS, ['yaml', firmware === 'esphome' ? 'YAML' : 'Config']] as [typeof tab, string][]).map(([t, l]) => (
                <button key={t} role="tab" aria-selected={tab === t} className={`tab ${tab === t ? 'on' : ''}`} onClick={() => setTab(t)}>{l}</button>
              ))}
            </div>
            {!check && <p className="muted small">Checking…</p>}
            {check && tab === 'checks' && (
              <>
                <Issues issues={check.issues} />
                <div className="power">
                  <div className="power-bar"><span className="peak" style={{ width: `${Math.min(100, check.power.peakMa / check.power.supplyMa * 100)}%` }} /></div>
                  <p className="small">{check.power.summary}</p>
                </div>
                {suggested && (
                  <p className="hint warn small"><span>{suggested.reason ?? (suggested.volts > supply.supplyVolts + 0.2 ? `This design needs a ${suggested.volts} V supply.` : 'The supply is too small for this design.')} Suggested: <strong>{suggested.label}</strong>{suggested.converters?.length ? `, plus ${suggested.converters.join(', ')}` : ''}.</span>
                    <button className="btn small" onClick={useSuggested}>Use suggested supply</button></p>
                )}
                {!board.isProduct && <NeedList check={check} />}
                <h4>The hub will see</h4>
                <ul className="entity-list">
                  {check.entities.map((e) => <li key={e.objectId}><span className="tag">{entityKindLabel(e.kind, entityHint(e, parts, catalog))}</span> {e.name}{e.unit ? ` (${e.unit})` : ''}</li>)}
                  {board.isProduct && <li className="muted small">Tasmota relays{board.id === 'sonoff-pow' ? ' and energy readings' : ''}</li>}
                </ul>
              </>
            )}
            {check && tab === 'yaml' && <pre className="code small">{check.config}</pre>}
            {check && tab !== 'checks' && tab !== 'yaml' && (
              <CircuitPanel plan={check.circuit} config={{ board: boardId, parts: board.isProduct ? [] : parts, name, ...supply }} board={board} catalog={catalog} tab={tab} />
            )}
          </section>
        </div>
        <div className="modal-foot">
          {error && <span className="hint bad">{error}</span>}
          {!error && errors === 0 && <span />}
          {!error && errors > 0 && <span className="muted small">{errors} wiring error{errors > 1 ? 's' : ''}: the board will log them at boot, like real firmware.</span>}
          <button className="btn ghost" onClick={requestClose}>Cancel</button>
          <button className="btn primary" disabled={saving || checking || !name.trim() || !room} onClick={flash}>{checking ? 'Checking…' : editing ? 'Flash & reboot' : 'Flash & power on'}</button>
        </div>
      </div>
      {confirmDiscard && (
        <ConfirmDialog
          title={editing ? 'Discard your rewiring?' : 'Discard this device?'}
          confirmLabel="Discard changes"
          cancelLabel={editing ? 'Keep rewiring' : 'Keep building'}
          danger
          onCancel={() => setConfirmDiscard(false)}
          onConfirm={() => { setConfirmDiscard(false); onClose() }}
        >
          <p className="muted">{editing ? `Your changes to ${device!.config.name} haven't been flashed. The board keeps its current wiring.` : 'Nothing has been flashed yet; the parts you added will be lost.'}</p>
        </ConfirmDialog>
      )}
      {ask?.kind === 'safety' && ask.reasons.length > 0 && (
        <ConfirmDialog
          key="safety"
          title="This build switches mains: flash anyway?"
          confirmLabel={confirms.length > 1 ? 'Continue' : editing ? 'Flash & reboot anyway' : 'Flash & power on anyway'}
          danger
          onCancel={() => setConfirms([])}
          onConfirm={confirmNext}
        >
          <p>Part of this build sits at mains voltage. In the sandbox nothing can hurt you, but a real board wired like this can:</p>
          <ul className="small">{ask.reasons.map((r) => <li key={r}>{r}</li>)}</ul>
          <p className="small muted">Mains wiring belongs in a closed enclosure, done or checked by a qualified electrician.</p>
        </ConfirmDialog>
      )}
      {ask?.kind === 'power' && ask.reasons.length > 0 && (
        <ConfirmDialog
          key="power"
          title="Power problem: flash anyway?"
          confirmLabel={editing ? 'Flash & reboot anyway' : 'Flash & power on anyway'}
          danger
          onCancel={() => setConfirms([])}
          onConfirm={confirmNext}
          extra={suggested ? <button className="btn" onClick={() => { useSuggested(); setConfirms([]) }}>Use suggested supply</button> : undefined}
        >
          <p>{ask.reasons[0].replace(/\.?$/, '')}, so a real board wired like this browns out or won&apos;t start.</p>
          {ask.reasons.length > 1 && <ul className="small">{ask.reasons.slice(1).map((r) => <li key={r}>{r}</li>)}</ul>}
          {suggested && <p className="small">Suggested supply: <strong>{suggested.label}</strong>{suggested.converters?.length ? `, plus ${suggested.converters.join(', ')}` : ''}.</p>}
        </ConfirmDialog>
      )}
    </div>
  )
}

/** What the planner says you need to buy on top of the board and parts. */
function NeedList({ check }: { check: DesignCheck }) {
  const added = check.circuit.bom.filter((b) => b.added && b.qty > 0 && b.category !== 'wiring' && b.category !== 'option')
  if (added.length === 0) return null
  return (
    <div className="need-list">
      <h4>To run this you also need</h4>
      <ul>
        {added.map((b) => <li key={b.ref + b.name}><strong>{b.qty > 1 ? `${b.qty} × ` : ''}{b.name}</strong> <span className="muted">({b.spec})</span><span className="small block muted">{b.why}</span></li>)}
      </ul>
    </div>
  )
}

/** Text that tells entityKindLabel what an entity is: its device class, ids and the part it comes from. */
function entityHint(e: DesignCheck['entities'][number], parts: PartConfig[], catalog: Catalog) {
  const owner = parts.find((p) => slug(p.name) === e.objectId || e.objectId.startsWith(`${slug(p.name)}_`) || p.name === e.name)
  return [e.deviceClass, e.key, e.objectId, e.name, owner?.part].filter(Boolean).join(' ') + (owner && catalog.parts.find((x) => x.id === owner.part)?.id === 'reed' ? ' contact' : '')
}
