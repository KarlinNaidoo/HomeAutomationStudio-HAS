import { act, fireEvent, render, screen, within } from '@testing-library/react'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { HomeView } from './App'
import { emptyHome, homeReducer, type HomeState } from './lib/homeState'
import type { AutomationRule, DeviceSnapshot } from './lib/types'

vi.mock('./lib/api', () => ({
  ApiError: class extends Error {},
  api: {
    saveAutomation: () => Promise.resolve({}),
    deleteAutomation: () => Promise.resolve(),
    automations: () => Promise.resolve([]),
    deviceUsages: () => Promise.resolve([]),
    saveSettings: () => Promise.resolve({}),
    deleteDevice: () => Promise.resolve(),
    updateDevice: () => Promise.resolve({}),
    energy: () => Promise.reject(new Error('offline')),
    history: () => Promise.resolve({ points: [] }),
    home: () => Promise.reject(new Error('n/a')),
    mqttTraffic: () => Promise.resolve({ capacity: 0, messages: [] }),
  },
}))

const relayDevice = (id: string, name: string, online: boolean): DeviceSnapshot => ({
  descriptor: { id, name, adapterId: 'tasmota', capabilities: [{ id: 'relay:on_off', kind: 'on_off', component: 'relay', writable: true }], metadata: {} },
  online,
  lastSeen: '2026-12-19T06:00:00Z',
  state: { 'relay:on_off': false },
})

const sunRule: AutomationRule = {
  id: 'dusk',
  name: 'Dusk lights',
  enabled: true,
  trigger: { deviceId: '', capabilityId: '', sun: 'sunset', offsetMinutes: 0, days: [] },
  conditions: [],
  actions: [{ deviceId: 'tasmota:geyser', capabilityId: 'relay:on_off', value: true }],
  cooldownMs: 0,
  needsLocation: true,
}

function homeWith(rules: AutomationRule[], location = false): HomeState {
  let s = homeReducer(emptyHome, { type: 'snapshot', devices: [relayDevice('tasmota:geyser', 'Geyser', true), relayDevice('tasmota:pool', 'Pool pump', false)] })
  s = homeReducer(s, {
    type: 'config',
    config: {
      ...emptyHome.config,
      settings: { ...emptyHome.config.settings, ...(location ? { latitude: -26.2, longitude: 28.05 } : {}) },
      devices: { 'tasmota:geyser': { adopted: true, favourite: false, componentNames: {} }, 'tasmota:pool': { adopted: true, favourite: false, componentNames: {} } },
    },
  })
  return homeReducer(s, { type: 'automations', rules })
}

beforeEach(() => {
  window.location.hash = ''
})

describe('round 3 UI', () => {
  it('closes the device drawer when the page changes', async () => {
    window.location.hash = '#/devices'
    render(<HomeView home={homeWith([])} status="live" onCommand={() => {}} />)
    fireEvent.click(screen.getByRole('row', { name: /Geyser/ }))
    expect(screen.getByRole('dialog', { name: 'Geyser details' })).toBeInTheDocument()
    await act(async () => {
      window.location.hash = '#/energy'
      window.dispatchEvent(new HashChangeEvent('hashchange'))
    })
    expect(screen.queryByRole('dialog', { name: 'Geyser details' })).not.toBeInTheDocument()
  })

  it('flags sun rules without a location with a link to Settings, and offers only online devices for actions', () => {
    window.location.hash = '#/automations'
    render(<HomeView home={homeWith([sunRule])} status="live" onCommand={() => {}} />)
    const card = screen.getByRole('article', { name: 'Dusk lights' })
    expect(within(card).getByText(/Needs location/)).toBeInTheDocument()
    expect(within(card).getByRole('link', { name: 'Settings' })).toHaveAttribute('href', '#/settings')

    fireEvent.click(within(card).getByRole('button', { name: /Edit/ }))
    const editor = screen.getByRole('dialog')
    expect(within(editor).getByRole('link', { name: 'add it in Settings' })).toHaveAttribute('href', '#/settings')
    const options = within(within(editor).getByLabelText('Action 1 device')).getAllByRole('option').map((o) => o.textContent)
    expect(options).toContain('Geyser')
    expect(options).not.toContain('Pool pump (offline)')
  })

  it('warns in Settings before clearing the location while sun rules exist', () => {
    window.location.hash = '#/settings'
    render(<HomeView home={homeWith([{ ...sunRule, needsLocation: false }], true)} status="live" onCommand={() => {}} />)
    expect(screen.queryByText(/uses sunrise or sunset/)).not.toBeInTheDocument()
    fireEvent.change(screen.getByLabelText('Latitude'), { target: { value: '' } })
    fireEvent.change(screen.getByLabelText('Longitude'), { target: { value: '' } })
    expect(screen.getByText(/“Dusk lights” uses sunrise or sunset/)).toBeInTheDocument()
  })
})
