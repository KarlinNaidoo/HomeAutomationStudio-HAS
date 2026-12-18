import { fireEvent, render, screen, within } from '@testing-library/react'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { HomeView } from './App'
import { emptyHome, homeReducer, type HomeState } from './lib/homeState'
import type { DeviceSnapshot, HomeConfig } from './lib/types'
import { describeAction, describeMatch } from './pages/AutomationsPage'
import { niceTicks } from './components/charts/useSize'
import { LineChart } from './components/charts/LineChart'
import { BarChart } from './components/charts/BarChart'
import { formatMoney, formatPower } from './lib/format'

const updateDevice = vi.fn((..._args: unknown[]) => Promise.resolve({}))
vi.mock('./lib/api', () => ({
  ApiError: class extends Error {},
  api: {
    updateDevice: (...args: unknown[]) => updateDevice(...args),
    energy: () => Promise.reject(new Error('offline')),
    history: () => Promise.resolve({ points: [] }),
    automations: () => Promise.resolve([]),
    home: () => Promise.reject(new Error('n/a')),
  },
}))

const lamp: DeviceSnapshot = {
  descriptor: {
    id: 'tasmota:lamp',
    name: 'Sonoff Basic',
    adapterId: 'tasmota',
    capabilities: [{ id: 'relay:on_off', kind: 'on_off', component: 'relay', writable: true }],
    metadata: {},
  },
  online: true,
  lastSeen: '2026-12-18T10:00:00Z',
  state: { 'relay:on_off': false },
}
const sensor: DeviceSnapshot = {
  descriptor: {
    id: 'mqtt:sensor',
    name: 'Hall sensor',
    adapterId: 'mqtt',
    capabilities: [{ id: 'temp:measurement', kind: 'measurement', component: 'temp', writable: false, unit: '°C', deviceClass: 'temperature' }],
    metadata: {},
  },
  online: true,
  lastSeen: '2026-12-18T10:00:00Z',
  state: { 'temp:measurement': 21.4 },
}

const config = (adopted: boolean): HomeConfig => ({
  ...emptyHome.config,
  rooms: [{ id: 'kitchen', name: 'Kitchen', icon: 'chef', order: 0 }],
  devices: {
    'tasmota:lamp': { name: 'Counter lights', roomId: 'kitchen', adopted, favourite: false, componentNames: {} },
    'mqtt:sensor': { adopted: true, favourite: false, componentNames: {} },
  },
})

function homeWith(adopted = true): HomeState {
  let s = homeReducer(emptyHome, { type: 'snapshot', devices: [lamp, sensor] })
  s = homeReducer(s, { type: 'config', config: config(adopted) })
  return s
}

beforeEach(() => {
  window.location.hash = ''
  updateDevice.mockClear()
})

describe('HomeView', () => {
  it('shows devices grouped by room with their own names', () => {
    render(<HomeView home={homeWith()} status="live" onCommand={() => {}} />)
    const kitchen = screen.getByRole('region', { name: 'Kitchen' })
    expect(within(kitchen).getByRole('article', { name: 'Counter lights' })).toBeInTheDocument()
    expect(screen.getByRole('article', { name: 'Hall sensor' })).toHaveTextContent('21.4')
    expect(screen.getByRole('status', { name: 'Connection' })).toHaveTextContent(/live/i)
  })

  it('toggles a device from its tile', () => {
    const onCommand = vi.fn()
    render(<HomeView home={homeWith()} status="live" onCommand={onCommand} />)
    fireEvent.click(screen.getByRole('switch', { name: 'Counter lights power' }))
    expect(onCommand).toHaveBeenCalledWith('tasmota:lamp', 'relay:on_off', true)
  })

  it('offers new devices in the discovery tray and adds them to a room', () => {
    render(<HomeView home={homeWith(false)} status="live" onCommand={() => {}} />)
    const tray = screen.getByRole('region', { name: 'New devices' })
    expect(tray).toHaveTextContent('1 new device found')
    fireEvent.change(within(tray).getByLabelText('Room for Counter lights'), { target: { value: 'kitchen' } })
    fireEvent.click(within(tray).getByRole('button', { name: 'Add' }))
    expect(updateDevice).toHaveBeenCalledWith('tasmota:lamp', { adopted: true, roomId: 'kitchen' })
  })

  it('opens the device drawer with controls and history', async () => {
    render(<HomeView home={homeWith()} status="live" onCommand={() => {}} />)
    fireEvent.click(screen.getByRole('button', { name: 'Open Hall sensor' }))
    const drawer = screen.getByRole('dialog', { name: 'Hall sensor details' })
    expect(within(drawer).getByLabelText('Room')).toBeInTheDocument()
    expect(await within(drawer).findByRole('img', { name: /^Temperature, latest 21.4/ })).toBeInTheDocument()
    fireEvent.click(within(drawer).getByRole('button', { name: 'Close' }))
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
  })

  it('navigates between pages and switches theme', () => {
    render(<HomeView home={homeWith()} status="reconnecting" onCommand={() => {}} />)
    fireEvent.click(screen.getByRole('button', { name: /devices/i }))
    expect(window.location.hash).toBe('#/devices')
    expect(screen.getByRole('heading', { level: 1, name: 'Devices' })).toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: 'Switch to light theme' }))
    expect(document.documentElement.dataset.theme).toBe('light')
  })
})

describe('automation sentences', () => {
  it('reads like plain English', () => {
    const h = homeWith()
    expect(describeMatch(h, { deviceId: 'mqtt:sensor', capabilityId: 'temp:measurement', above: 25 })).toBe('Hall sensor temp rises above 25 °C')
    expect(describeAction(h, { deviceId: 'tasmota:lamp', capabilityId: 'relay:on_off', value: true, delayMs: 5000 })).toBe('turn on Counter lights after 5s')
  })
})

describe('charts', () => {
  it('picks round axis ticks', () => {
    expect(niceTicks(0, 37)).toEqual([0, 10, 20, 30, 40])
    expect(niceTicks(18.2, 23.9)).toEqual([18, 20, 22, 24])
  })

  it('draws a line chart and an empty state', () => {
    const { rerender } = render(<LineChart points={[]} label="Temp" formatValue={String} />)
    expect(screen.getByText('No history yet')).toBeInTheDocument()
    rerender(<LineChart points={[{ t: 0, v: 1 }, { t: 60_000, v: 3 }]} label="Temp" formatValue={(v) => `${v} °C`} />)
    expect(screen.getByRole('img', { name: 'Temp, latest 3 °C' })).toBeInTheDocument()
  })

  it('labels each bar for screen readers', () => {
    render(<BarChart bars={[{ key: 'a', label: 'Mon', value: 2 }, { key: 'b', label: 'Tue', value: 5 }]} label="Daily kWh" formatValue={(v) => `${v} kWh`} />)
    expect(screen.getByLabelText('Tue: 5 kWh')).toBeInTheDocument()
  })
})

describe('formatting', () => {
  it('formats rands and watts', () => {
    expect(formatMoney(12.5)).toMatch(/R\s?12[,.]50/)
    expect(formatPower(60)).toBe('60 W')
    expect(formatPower(3000)).toBe('3.0 kW')
  })
})

describe('small numbers', () => {
  it('keeps tiny kWh readable', async () => {
    const { formatKwh } = await import('./lib/format')
    const { formatTick } = await import('./components/charts/useSize')
    expect(formatKwh(0.0021)).toBe('0.002 kWh')
    expect(formatKwh(2.345)).toBe('2.35 kWh')
    const labels = niceTicks(0, 0.0021).map(formatTick)
    expect(new Set(labels).size).toBe(labels.length)
    expect(labels).toContain('0.002')
  })
})
