import { render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { vi } from 'vitest'
import type { Catalog, DesignCheck, DesignIssue, WorldView } from './lib/types'

const apiMock = vi.hoisted(() => ({ check: vi.fn(), addDevice: vi.fn(), updateDevice: vi.fn() }))
vi.mock('./lib/api', () => ({ api: apiMock }))
const { DeviceBuilder } = await import('./components/DeviceBuilder')

const catalog = {
  boards: [{ id: 'esp32-c6', name: 'ESP32-C6 DevKit', chip: 'ESP32-C6', family: 'esp32', summary: 'Wi-Fi 6, BLE, Thread', platformBoard: '', firmwares: ['esphome'], pins: [], idleMa: 80, hasBle: true, isProduct: false, defaultSda: 'GPIO6', defaultScl: 'GPIO7' }],
  parts: [], supplies: [],
} as unknown as Catalog
const world = { rooms: [{ config: { id: 'kitchen', name: 'Kitchen' } }], devices: [] } as unknown as WorldView
const result = (issues: DesignIssue[], peakMa = 100): DesignCheck => ({
  issues, power: { idleMa: 0, peakMa, supplyMa: 1000, summary: '' }, entities: [], config: '',
  circuit: { supply: '', rails: [], bom: [], strips: [], issues, schematic: { rails: [], blocks: [], links: [] } },
})

describe('Flash confirmations', () => {
  beforeEach(() => { apiMock.check.mockReset(); apiMock.addDevice.mockReset() })

  it('shows an accurate mains-safety confirm, not a power one, decided on a fresh check', async () => {
    const hlw: DesignIssue = { level: 'error', code: 'mains.meter-danger', category: 'safety', message: 'The HLW8012 is at mains potential.' }
    apiMock.check.mockResolvedValue(result([hlw]))
    render(<DeviceBuilder catalog={catalog} world={world} onClose={() => {}} onSaved={() => {}} />)
    await userEvent.type(screen.getByLabelText('Name'), 'Kettle')
    await userEvent.click(screen.getByRole('button', { name: 'Flash & power on' }))
    const dialog = await screen.findByRole('alertdialog')
    expect(dialog).toHaveAccessibleName('This build switches mains: flash anyway?')
    expect(dialog).toHaveTextContent('The HLW8012 is at mains potential.')
    expect(screen.queryByText(/Power problem/)).toBeNull()
    expect(apiMock.check).toHaveBeenLastCalledWith(expect.objectContaining({ name: 'Kettle' }))
  })

  it('never opens a dialog without a reason, and flashes a clean design straight away', async () => {
    apiMock.check.mockResolvedValue(result([]))
    apiMock.addDevice.mockResolvedValue({ id: 'new1' })
    const saved = vi.fn()
    render(<DeviceBuilder catalog={catalog} world={world} onClose={() => {}} onSaved={saved} />)
    await userEvent.type(screen.getByLabelText('Name'), 'Lamp')
    await userEvent.click(screen.getByRole('button', { name: 'Flash & power on' }))
    await waitFor(() => expect(saved).toHaveBeenCalledWith('new1'))
    expect(screen.queryByRole('alertdialog')).toBeNull()
  })

  it('keeps the power reasons it opened with, even if a later check clears them', async () => {
    const small: DesignIssue = { level: 'error', code: 'supply.too-small', category: 'power', message: 'The 1 A supply is too small.' }
    apiMock.check.mockResolvedValue(result([small]))
    render(<DeviceBuilder catalog={catalog} world={world} onClose={() => {}} onSaved={() => {}} />)
    await userEvent.type(screen.getByLabelText('Name'), 'Strip')
    await userEvent.click(screen.getByRole('button', { name: 'Flash & power on' }))
    const dialog = await screen.findByRole('alertdialog')
    expect(dialog).toHaveAccessibleName('Power problem: flash anyway?')
    // A debounced re-check landing after the dialog opened used to blank the reason (", so a real board…").
    apiMock.check.mockResolvedValue(result([]))
    await new Promise((r) => setTimeout(r, 400))
    expect(screen.getByRole('alertdialog')).toHaveTextContent('The 1 A supply is too small, so a real board')
  })

  it('gives board buttons accessible names', () => {
    apiMock.check.mockResolvedValue(result([]))
    render(<DeviceBuilder catalog={catalog} world={world} onClose={() => {}} onSaved={() => {}} />)
    expect(screen.getByRole('button', { name: 'ESP32-C6 DevKit: Wi-Fi 6, BLE, Thread' })).toBeInTheDocument()
  })
})
