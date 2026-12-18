import { describe, expect, it, vi } from 'vitest'
import { fireEvent, render, screen, within } from '@testing-library/react'
import { HomeView } from './App'
import { emptyHome, homeReducer } from './lib/homeState'
import type { DeviceSnapshot } from './lib/types'
import { parseValue, slug } from './components/AutomationsView'

const devices: DeviceSnapshot[] = [
  {
    descriptor: {
      id: 'mqtt:strip',
      name: 'led-strip',
      adapterId: 'mqtt',
      model: 'esp32-s3',
      capabilities: [
        { id: 'led_strip:on_off', kind: 'on_off', component: 'led_strip', writable: true },
        { id: 'led_strip:brightness', kind: 'brightness', component: 'led_strip', writable: true, min: 0, max: 100, unit: '%' },
        { id: 'led_strip:color_rgb', kind: 'color_rgb', component: 'led_strip', writable: true },
        { id: 'led_strip:effect', kind: 'effect', component: 'led_strip', writable: true, options: ['None', 'Rainbow'] },
        { id: 'wifi_signal:measurement', kind: 'measurement', component: 'wifi_signal', writable: false, unit: 'dBm' },
      ],
      metadata: { 'name.led_strip': 'LED Strip' },
    },
    online: true,
    lastSeen: '',
    state: { 'led_strip:on_off': false, 'led_strip:brightness': 50, 'led_strip:color_rgb': '#ff0000', 'wifi_signal:measurement': -58 },
  },
  {
    descriptor: {
      id: 'tasmota:K',
      name: 'Kitchen Light',
      adapterId: 'tasmota',
      model: 'Sonoff Basic',
      capabilities: [{ id: 'relay:on_off', kind: 'on_off', component: 'relay', writable: true }],
      metadata: {},
    },
    online: false,
    lastSeen: '',
    state: { 'relay:on_off': true },
  },
]

const home = homeReducer(emptyHome, { type: 'snapshot', devices })

describe('HomeView', () => {
  it('renders every device with its live state', () => {
    render(<HomeView home={home} status="live" onCommand={() => {}} />)
    expect(screen.getByRole('status', { name: 'Connection' })).toHaveTextContent('Live')
    expect(screen.getByText('2 devices, 1 offline')).toBeInTheDocument()
    const strip = screen.getByRole('article', { name: 'led-strip' })
    expect(within(strip).getByText('LED Strip')).toBeInTheDocument()
    expect(within(strip).getByTestId('reading-wifi_signal:measurement')).toHaveTextContent('-58 dBm')
    expect(within(strip).getByRole('switch')).toHaveAttribute('aria-checked', 'false')
    expect(within(strip).getByLabelText('led_strip colour')).toHaveValue('#ff0000')
  })

  it('sends commands from controls', () => {
    const onCommand = vi.fn()
    render(<HomeView home={home} status="live" onCommand={onCommand} />)
    const strip = screen.getByRole('article', { name: 'led-strip' })
    fireEvent.click(within(strip).getByRole('switch'))
    expect(onCommand).toHaveBeenCalledWith('mqtt:strip', 'led_strip:on_off', true)
    fireEvent.change(within(strip).getByLabelText('led_strip effect'), { target: { value: 'Rainbow' } })
    expect(onCommand).toHaveBeenCalledWith('mqtt:strip', 'led_strip:effect', 'Rainbow')
  })

  it('disables controls of offline devices', () => {
    render(<HomeView home={home} status="reconnecting" onCommand={() => {}} />)
    const kitchen = screen.getByRole('article', { name: 'Kitchen Light' })
    expect(within(kitchen).getByRole('switch')).toBeDisabled()
    expect(within(kitchen).getByText('Offline')).toBeInTheDocument()
    expect(screen.getByRole('status', { name: 'Connection' })).toHaveTextContent('Reconnecting')
  })

  it('shows a helpful empty state', () => {
    render(<HomeView home={emptyHome} status="live" onCommand={() => {}} />)
    expect(screen.getByText(/No devices yet/)).toBeInTheDocument()
  })
})

describe('automation form helpers', () => {
  it('parses values', () => {
    expect(parseValue('on')).toBe(true)
    expect(parseValue('false')).toBe(false)
    expect(parseValue('21.5')).toBe(21.5)
    expect(parseValue('#ff0000')).toBe('#ff0000')
  })
  it('slugs names', () => {
    expect(slug('Hallway Motion Light!')).toBe('hallway-motion-light')
    expect(slug('!!!')).toBe('automation')
  })
})
