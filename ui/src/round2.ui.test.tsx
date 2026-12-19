import { fireEvent, render, screen, within } from '@testing-library/react'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { HomeView } from './App'
import { emptyHome, homeReducer, type HomeState } from './lib/homeState'
import type { AutomationRule, DeviceSnapshot } from './lib/types'
import { LineChart } from './components/charts/LineChart'

const saveAutomation = vi.fn((..._args: unknown[]): Promise<unknown> => Promise.resolve({}))
const automations = vi.fn((): Promise<AutomationRule[]> => Promise.resolve([]))
const deviceUsages = vi.fn((..._args: unknown[]): Promise<{ id: string; name: string }[]> => Promise.resolve([]))
const saveSettings = vi.fn((..._args: unknown[]): Promise<unknown> => Promise.resolve({}))
vi.mock('./lib/api', () => ({
  ApiError: class extends Error {
    constructor(
      message: string,
      readonly status: number,
    ) {
      super(message)
    }
  },
  api: {
    saveAutomation: (...args: unknown[]) => saveAutomation(...args),
    automations: () => automations(),
    deviceUsages: (...args: unknown[]) => deviceUsages(...args),
    saveSettings: (...args: unknown[]) => saveSettings(...args),
    deleteDevice: () => Promise.resolve(),
    deleteAutomation: () => Promise.resolve(),
    updateDevice: () => Promise.resolve({}),
    energy: () => Promise.reject(new Error('offline')),
    history: () => Promise.resolve({ points: [] }),
    home: () => Promise.reject(new Error('n/a')),
    mqttTraffic: () => Promise.resolve({ capacity: 0, messages: [] }),
  },
}))

const geyser: DeviceSnapshot = {
  descriptor: { id: 'tasmota:geyser', name: 'Geyser', adapterId: 'tasmota', capabilities: [{ id: 'relay:on_off', kind: 'on_off', component: 'relay', writable: true }], metadata: {} },
  online: true,
  lastSeen: '2026-12-19T06:00:00Z',
  state: { 'relay:on_off': false },
}

function homeWith(rules?: AutomationRule[]): HomeState {
  let s = homeReducer(emptyHome, { type: 'snapshot', devices: [geyser] })
  s = homeReducer(s, {
    type: 'config',
    config: { ...emptyHome.config, devices: { 'tasmota:geyser': { adopted: true, favourite: false, componentNames: {} } } },
  })
  if (rules) s = homeReducer(s, { type: 'automations', rules })
  return s
}

beforeEach(() => {
  window.location.hash = ''
  saveAutomation.mockClear()
  automations.mockClear()
  deviceUsages.mockClear()
  saveSettings.mockClear()
})

describe('schedule automations', () => {
  it('creates a weekday time rule in the editor', async () => {
    window.location.hash = '#/automations'
    render(<HomeView home={homeWith([])} status="live" onCommand={() => {}} />)
    // The list came with the home state: no second fetch.
    expect(automations).not.toHaveBeenCalled()
    fireEvent.click(screen.getByRole('button', { name: 'Create your first automation' }))
    const editor = screen.getByRole('dialog', { name: 'New automation' })
    fireEvent.change(within(editor).getByLabelText('Name'), { target: { value: 'Morning geyser' } })
    fireEvent.click(within(editor).getByRole('radio', { name: 'At a time' }))
    fireEvent.change(within(editor).getByLabelText('Time (24 h)'), { target: { value: '4:00' } })
    fireEvent.click(within(editor).getByRole('button', { name: 'Weekdays' }))
    expect(within(editor).getByRole('button', { name: 'Saturday' })).toHaveAttribute('aria-pressed', 'false')
    expect(within(editor).getByText('Every weekday at 04:00')).toBeInTheDocument()
    fireEvent.change(within(editor).getByLabelText('Action 1 device'), { target: { value: 'tasmota:geyser' } })
    fireEvent.change(within(editor).getByLabelText('Action 1 delay'), { target: { value: '30' } })
    fireEvent.change(within(editor).getByLabelText('Action 1 delay unit'), { target: { value: 'h' } })
    fireEvent.click(within(editor).getByRole('button', { name: 'Save automation' }))
    expect(within(editor).getByRole('alert')).toHaveTextContent('at most 24 hours')
    expect(saveAutomation).not.toHaveBeenCalled()
    fireEvent.change(within(editor).getByLabelText('Action 1 delay'), { target: { value: '0' } })
    fireEvent.click(within(editor).getByRole('button', { name: 'Save automation' }))
    await vi.waitFor(() =>
      expect(saveAutomation).toHaveBeenCalledWith(
        expect.objectContaining({ id: 'morning-geyser', trigger: { deviceId: '', capabilityId: '', time: '04:00', days: [1, 2, 3, 4, 5] } }),
      ),
    )
  })

  it('offers the geyser timer and shows last run and missing devices on cards', async () => {
    window.location.hash = '#/automations'
    const rules: AutomationRule[] = [
      {
        id: 'night',
        name: 'Night',
        enabled: true,
        trigger: { deviceId: '', capabilityId: '', time: '22:00', days: [] },
        conditions: [],
        actions: [{ deviceId: 'mqtt:old-lamp', capabilityId: 'light:on_off', value: false }],
        cooldownMs: 0,
        lastRunAt: null,
        missingDevices: ['mqtt:old-lamp'],
      },
      {
        id: 'morning',
        name: 'Morning',
        enabled: true,
        trigger: { deviceId: '', capabilityId: '', time: '04:00', days: [1, 2, 3, 4, 5] },
        conditions: [],
        actions: [{ deviceId: 'tasmota:geyser', capabilityId: 'relay:on_off', value: true }],
        cooldownMs: 0,
        lastRunAt: new Date().toISOString(),
        missingDevices: [],
      },
    ]
    render(<HomeView home={homeWith(rules)} status="live" onCommand={() => {}} />)
    const night = screen.getByRole('article', { name: 'Night' })
    expect(within(night).getByText('Every day at 22:00, change Missing device')).toBeInTheDocument()
    expect(within(night).getByText(/Never ran/)).toBeInTheDocument()
    expect(within(night).getByText('Device missing')).toBeInTheDocument()
    expect(within(night).getByRole('switch', { name: 'Night enabled' })).toBeEnabled()
    const morning = screen.getByRole('article', { name: 'Morning' })
    expect(within(morning).getByText('Every weekday at 04:00, turn on Geyser')).toBeInTheDocument()
    expect(within(morning).getByText(/Last ran \d\d:\d\d/)).toBeInTheDocument()

    saveAutomation.mockClear()
    fireEvent.click(screen.getByRole('button', { name: /Geyser timer/ }))
    // Two schedule rules, saved straight away: on at 04:00, off at 06:00 on weekdays.
    await vi.waitFor(() => expect(saveAutomation).toHaveBeenCalledTimes(2))
    expect(saveAutomation).toHaveBeenNthCalledWith(1, expect.objectContaining({ name: 'Geyser timer: on', trigger: expect.objectContaining({ time: '04:00', days: [1, 2, 3, 4, 5] }) }))
    expect(saveAutomation).toHaveBeenNthCalledWith(
      2,
      expect.objectContaining({ name: 'Geyser timer: off', trigger: expect.objectContaining({ time: '06:00' }), actions: [expect.objectContaining({ value: false })] }),
    )
  })
})

describe('forgetting a device', () => {
  it('warns which automations use it', async () => {
    deviceUsages.mockResolvedValueOnce([
      { id: 'a', name: 'Morning' },
      { id: 'b', name: 'Night' },
    ])
    render(<HomeView home={homeWith([])} status="live" onCommand={() => {}} />)
    fireEvent.click(screen.getAllByRole('button', { name: 'Open Geyser' })[0])
    const drawer = screen.getByRole('dialog', { name: 'Geyser details' })
    expect(within(drawer).getByRole('switch', { name: 'Geyser power' })).toBeInTheDocument()
    fireEvent.click(within(drawer).getByRole('button', { name: 'Forget Geyser' }))
    expect(await within(drawer).findByText(/Used by 2 automations: Morning, Night/)).toBeInTheDocument()
    expect(deviceUsages).toHaveBeenCalledWith('tasmota:geyser')
  })
})

describe('settings', () => {
  it('accepts a decimal comma for the tariff and names the icon choices', async () => {
    window.location.hash = '#/settings'
    const h = homeReducer(homeWith([]), { type: 'config', config: { ...homeWith().config, rooms: [{ id: 'lounge', name: 'Lounge', icon: 'sofa', order: 0 }] } })
    render(<HomeView home={h} status="live" onCommand={() => {}} />)
    expect(screen.getByRole('radio', { name: 'Sofa (living room)' })).toHaveAttribute('aria-checked', 'true')
    fireEvent.change(screen.getByLabelText(/Electricity price per kWh/), { target: { value: '3,75' } })
    fireEvent.click(screen.getByRole('button', { name: 'Save' }))
    await vi.waitFor(() => expect(saveSettings).toHaveBeenCalledWith(expect.objectContaining({ tariffPerKwh: 3.75, latitude: null, longitude: null })))
  })
})

describe('clearing the home location', () => {
  it('sends clearLocation when both fields are emptied', async () => {
    window.location.hash = '#/settings'
    const base = homeWith([])
    const h = homeReducer(base, { type: 'config', config: { ...base.config, settings: { ...base.config.settings, latitude: -26.2, longitude: 28 } } })
    render(<HomeView home={h} status="live" onCommand={() => {}} />)
    fireEvent.change(screen.getByLabelText('Latitude'), { target: { value: '' } })
    fireEvent.change(screen.getByLabelText('Longitude'), { target: { value: '' } })
    fireEvent.click(screen.getByRole('button', { name: 'Save' }))
    await vi.waitFor(() => expect(saveSettings).toHaveBeenCalledWith(expect.objectContaining({ clearLocation: true, latitude: null, longitude: null })))
  })
})

describe('binary charts', () => {
  it('labels the y-axis Off and On', () => {
    const { container } = render(
      <LineChart
        points={[
          { t: 0, v: 0 },
          { t: 60_000, v: 1 },
        ]}
        label="Relay"
        formatValue={(v) => (v >= 0.5 ? 'On' : 'Off')}
        yTicks={[0, 1]}
        formatYTick={(v) => (v >= 0.5 ? 'On' : 'Off')}
        step
      />,
    )
    const ticks = [...container.querySelectorAll('text.tick')].map((t) => t.textContent)
    expect(ticks).toContain('Off')
    expect(ticks).toContain('On')
    expect(ticks).not.toContain('0,5')
  })
})
