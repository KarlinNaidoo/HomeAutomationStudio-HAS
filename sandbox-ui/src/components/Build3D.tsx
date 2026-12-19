import { useEffect, useRef, useState } from 'react'
import * as THREE from 'three'
import { OrbitControls } from 'three/examples/jsm/controls/OrbitControls.js'
import { CSS2DObject, CSS2DRenderer } from 'three/examples/jsm/renderers/CSS2DRenderer.js'
import type { BoardSpec, CircuitPlan, DeviceConfig, DeviceView, PartSpec } from '../lib/types'
import { ledTint, stripProfile, stripState } from '../lib/circuit'
import { fmtAmps, withMm2 } from '../lib/format'
import { layoutLabels, placeLabel, type LabelSpot, type ScreenBox } from '../lib/labels3d'

interface Props {
  config: Pick<DeviceConfig, 'board' | 'parts' | 'supplyKind' | 'supplyVolts' | 'supplyMa' | 'name'>
  plan: CircuitPlan
  board: BoardSpec
  parts: PartSpec[]
  device?: DeviceView
}

/** Live values the render loop reads without rebuilding the scene. */
interface LiveRef { device?: DeviceView; preview: number }

const RED = 0xd9312b
const BLACK = 0x202226
const DATA = 0x39c46e
const SIG = 0xf2c230

/** A 3D model of the whole build: supply, converters, controller, parts, LED strips and every wire, with the strip lit live. */
export default function Build3D({ config, plan, board, parts, device }: Props) {
  const host = useRef<HTMLDivElement>(null)
  const live = useRef<LiveRef>({ device, preview: 1 })
  const [failed, setFailed] = useState<string | null>(null)
  const [labels, setLabels] = useState(true)
  const [preview, setPreview] = useState(1)
  live.current.device = device
  live.current.preview = preview
  const labelsRef = useRef(labels)
  labelsRef.current = labels
  const key = JSON.stringify([config.board, config.parts, config.supplyKind, config.supplyVolts, config.supplyMa, plan.strips, plan.rails.map((r) => r.id)])

  useEffect(() => {
    const el = host.current
    if (!el) return
    let renderer: THREE.WebGLRenderer
    try {
      renderer = new THREE.WebGLRenderer({ antialias: true, alpha: true })
    } catch (e) {
      setFailed('3D needs WebGL, which this browser has turned off.')
      return
    }
    setFailed(null)
    const width = () => el.clientWidth || 600
    const height = () => el.clientHeight || 420
    renderer.setPixelRatio(Math.min(2, window.devicePixelRatio))
    renderer.setSize(width(), height())
    renderer.shadowMap.enabled = true
    el.appendChild(renderer.domElement)
    const labelRenderer = new CSS2DRenderer()
    labelRenderer.setSize(width(), height())
    labelRenderer.domElement.className = 'build3d-labels'
    el.appendChild(labelRenderer.domElement)

    const scene = new THREE.Scene()
    const camera = new THREE.PerspectiveCamera(40, width() / height(), 0.1, 200)
    camera.position.set(2, 11, 13)
    const controls = new OrbitControls(camera, renderer.domElement)
    controls.enableDamping = true
    controls.target.set(0, 0, -1)
    controls.maxPolarAngle = Math.PI * 0.48

    scene.add(new THREE.HemisphereLight(0xbfd4ff, 0x20242e, 1.6))
    const sun = new THREE.DirectionalLight(0xffffff, 2.2)
    sun.position.set(6, 14, 8)
    sun.castShadow = true
    sun.shadow.mapSize.set(1024, 1024)
    Object.assign(sun.shadow.camera, { left: -14, right: 14, top: 12, bottom: -12 })
    scene.add(sun)

    const disposables: { dispose: () => void }[] = []
    const mat = (color: number, extra: Partial<THREE.MeshStandardMaterialParameters> = {}) => {
      const m = new THREE.MeshStandardMaterial({ color, roughness: 0.6, metalness: 0.1, ...extra })
      disposables.push(m)
      return m
    }
    const box = (w: number, h: number, d: number, m: THREE.Material, x: number, y: number, z: number, parent: THREE.Object3D = scene) => {
      const g = new THREE.BoxGeometry(w, h, d)
      disposables.push(g)
      const mesh = new THREE.Mesh(g, m)
      mesh.position.set(x, y, z)
      mesh.castShadow = true
      mesh.receiveShadow = true
      parent.add(mesh)
      return mesh
    }
    const cyl = (r: number, h: number, m: THREE.Material, x: number, y: number, z: number, parent: THREE.Object3D = scene) => {
      const g = new THREE.CylinderGeometry(r, r, h, 20)
      disposables.push(g)
      const mesh = new THREE.Mesh(g, m)
      mesh.position.set(x, y, z)
      mesh.castShadow = true
      parent.add(mesh)
      return mesh
    }
    const labelObjs: CSS2DObject[] = []
    const placed: LabelSpot[] = []
    const label = (text: string, sub: string, at: THREE.Vector3, tone = '') => {
      // The CSS2D renderer owns the outer element's transform; the screen-space layout nudges the inner one.
      const outer = document.createElement('div')
      const div = document.createElement('div')
      div.className = `build3d-label ${tone}`
      div.innerHTML = `<strong></strong><span></span>`
      div.querySelector('strong')!.textContent = text
      div.querySelector('span')!.textContent = sub
      outer.appendChild(div)
      const o = new CSS2DObject(outer)
      // Labels on the far left (supply, converters) grow rightwards so they never clip at the stage edge,
      // and the supply's sits higher than the converter's so the two don't pile up.
      if (at.x < -3) o.center.set(0.1, 0.5)
      if (at.x < -6) at = at.clone().add(new THREE.Vector3(0, 0.6, -0.4))
      // Neighbouring labels would overlap on screen: stagger them vertically.
      const spot = placeLabel(placed, { x: at.x, y: at.y, z: at.z })
      o.position.set(spot.x, spot.y, spot.z)
      scene.add(o)
      labelObjs.push(o)
    }
    const wire = (pts: [number, number, number][], color: number, r = 0.035) => {
      const curve = new THREE.CatmullRomCurve3(pts.map((p) => new THREE.Vector3(...p)), false, 'centripetal')
      const g = new THREE.TubeGeometry(curve, Math.max(24, pts.length * 16), r, 8, false)
      disposables.push(g)
      const mesh = new THREE.Mesh(g, mat(color, { roughness: 0.45 }))
      mesh.castShadow = true
      scene.add(mesh)
    }
    /** A wire that leaves a pin, arcs up and lands on another pin. */
    const run = (a: [number, number, number], b: [number, number, number], color: number, lift = 0.6, r = 0.035) => {
      const mid: [number, number, number] = [(a[0] + b[0]) / 2, Math.max(a[1], b[1]) + lift, (a[2] + b[2]) / 2]
      wire([a, [a[0], a[1] + lift * 0.5, a[2]], mid, [b[0], b[1] + lift * 0.5, b[2]], b], color, r)
    }

    // Workbench.
    const benchG = new THREE.PlaneGeometry(40, 26)
    disposables.push(benchG)
    const bench = new THREE.Mesh(benchG, mat(0x1a1f2b, { roughness: 0.95 }))
    bench.rotation.x = -Math.PI / 2
    bench.receiveShadow = true
    scene.add(bench)
    const grid = new THREE.GridHelper(40, 40, 0x2a3142, 0x222836)
    grid.position.y = 0.002
    scene.add(grid)
    disposables.push(grid.geometry, grid.material as THREE.Material)

    // ---- supply
    const supply = plan.rails.find((r) => r.id === 'src')
    const srcV = supply?.volts ?? 5
    let srcPlus: [number, number, number] = [-7, 0.5, 1]
    let srcMinus: [number, number, number] = [-7, 0.5, 1.2]
    if (config.supplyKind === 'psu') {
      const psu = new THREE.Group()
      psu.position.set(-7.5, 0, 1)
      scene.add(psu)
      box(2.6, 0.8, 1.3, mat(0xb9c0cc, { metalness: 0.85, roughness: 0.35 }), 0, 0.4, 0, psu)
      for (let i = 0; i < 7; i++) box(0.16, 0.6, 0.02, mat(0x808894, { metalness: 0.7 }), -1 + i * 0.32, 0.45, -0.66, psu) // vents
      box(0.5, 0.35, 1.3, mat(0x1c1c1c), 1.55, 0.25, 0, psu) // terminal block
      for (let i = 0; i < 5; i++) cyl(0.06, 0.05, mat(0xd0d4da, { metalness: 0.9 }), 1.55, 0.45, -0.48 + i * 0.24, psu)
      srcPlus = [-5.95, 0.45, 1.24]
      srcMinus = [-5.95, 0.45, 1.48]
      label('PSU1', `${plan.supply}`, new THREE.Vector3(-7.5, 1.3, 1))
    } else if (config.supplyKind === 'mains') {
      box(0.9, 0.5, 0.6, mat(0x111111), -7, 0.25, 1)
      run([-8.5, 0.1, 1], [-7.45, 0.25, 1], 0x7a4b2a, 0.2, 0.05)
      run([-8.5, 0.1, 1.2], [-7.45, 0.25, 1.15], 0x2a5aa0, 0.2, 0.05)
      srcPlus = [-6.55, 0.3, 0.9]
      srcMinus = [-6.55, 0.3, 1.1]
      label('PS1', 'HLK-PM01 · 230 V AC → 5 V', new THREE.Vector3(-7, 0.9, 1), 'warn')
    } else if (config.supplyKind === 'battery') {
      const cell = cyl(0.18, 1.3, mat(0x2f6fd6, { metalness: 0.3 }), -7, 0.2, 1)
      cell.rotation.z = Math.PI / 2
      box(0.5, 0.04, 0.35, mat(0x1d4fa8), -5.9, 0.05, 1)
      srcPlus = [-5.7, 0.1, 0.9]
      srcMinus = [-5.7, 0.1, 1.1]
      label('BT1', '18650 + TP4056 charger', new THREE.Vector3(-6.6, 0.8, 1))
    } else {
      box(0.8, 0.8, 0.45, mat(0xeeeeee, { roughness: 0.4 }), -7.5, 0.4, 1)
      srcPlus = [-7.1, 0.25, 1]
      srcMinus = srcPlus
      label('PSU1', plan.supply, new THREE.Vector3(-7.5, 1.2, 1))
    }

    // ---- converters
    const rail5 = plan.rails.find((r) => r.id === '5v')
    const rail12 = plan.rails.find((r) => r.id === '12v')
    let logicPlus = srcPlus
    let logicMinus = srcMinus
    const converter = (r: typeof rail5, z: number) => {
      if (!r || r.fedFrom !== 'src') return null
      const g = new THREE.Group()
      g.position.set(-4.6, 0, z)
      scene.add(g)
      box(0.9, 0.05, 0.5, mat(0x1d4fa8), 0, 0.05, 0, g)
      cyl(0.16, 0.18, mat(0x2b2b2b), -0.15, 0.17, 0, g) // inductor
      box(0.14, 0.14, 0.14, mat(0x3b7bff), 0.28, 0.15, 0.12, g) // trim pot
      cyl(0.08, 0.2, mat(0x222a44), 0.3, 0.17, -0.12, g)
      label(r.sourceRef, `${r.source} → ${r.label}`, new THREE.Vector3(-4.6, 0.7, z))
      run(srcPlus, [-5.05, 0.08, z - 0.08], RED)
      run(srcMinus, [-5.05, 0.08, z + 0.08], BLACK)
      return { plus: [-4.15, 0.08, z - 0.08] as [number, number, number], minus: [-4.15, 0.08, z + 0.08] as [number, number, number] }
    }
    const c12 = converter(rail12, -0.6)
    const c5 = converter(rail5, 1)
    if (c5) { logicPlus = c5.plus; logicMinus = c5.minus }

    // ---- controller
    const mcu = new THREE.Group()
    mcu.position.set(-2, 0, 1)
    scene.add(mcu)
    const isPi = board.family === 'rpi'
    const pcbW = isPi ? (board.id === 'rpi-4' ? 2.6 : 1.9) : board.id === 'esp8266-d1mini' ? 0.9 : 1.6
    const pcbD = isPi ? (board.id === 'rpi-4' ? 1.7 : 0.9) : board.id === 'esp8266-d1mini' ? 0.8 : 0.7
    box(pcbW, 0.06, pcbD, mat(isPi ? 0x1e7d3a : 0x15161a), 0, 0.12, 0, mcu)
    for (let i = 0; i < 14; i++) {
      box(0.05, 0.12, 0.05, mat(0xc9a63c, { metalness: 0.9 }), -pcbW / 2 + 0.1 + (i * (pcbW - 0.2)) / 13, 0.06, -pcbD / 2 + 0.05, mcu)
      box(0.05, 0.12, 0.05, mat(0xc9a63c, { metalness: 0.9 }), -pcbW / 2 + 0.1 + (i * (pcbW - 0.2)) / 13, 0.06, pcbD / 2 - 0.05, mcu)
    }
    if (isPi) {
      box(0.45, 0.06, 0.45, mat(0x333333), 0, 0.18, 0, mcu)
    } else {
      box(0.55, 0.06, 0.42, mat(0xb8bec8, { metalness: 0.9, roughness: 0.25 }), 0.25, 0.18, 0, mcu) // RF shield
      box(0.18, 0.02, 0.42, mat(0x0f0f0f), 0.65, 0.16, 0, mcu) // antenna
    }
    box(0.18, 0.08, 0.22, mat(0xc0c4ca, { metalness: 0.9 }), -pcbW / 2 + 0.06, 0.19, 0, mcu) // USB
    const led = cyl(0.03, 0.03, new THREE.MeshBasicMaterial({ color: 0x40ff80 }), -0.4, 0.17, 0.2, mcu)
    disposables.push(led.material as THREE.Material)
    label('U1', board.name, new THREE.Vector3(-2, 0.9, 1))
    const vin: [number, number, number] = [-2 - pcbW / 2 + 0.1, 0.18, 1 + pcbD / 2 - 0.05]
    const gndPin: [number, number, number] = [-2 - pcbW / 2 + 0.25, 0.18, 1 + pcbD / 2 - 0.05]
    if (config.supplyKind === 'usb') run([-7.1, 0.3, 1], [-2 - pcbW / 2, 0.19, 1], 0x2a2a2a, 0.5, 0.05) // USB cable
    else { run(logicPlus, vin, RED); run(logicMinus, gndPin, BLACK) }
    const pinAt = (i: number): [number, number, number] => [-2 - pcbW / 2 + 0.4 + ((i % 10) * (pcbW - 0.5)) / 9, 0.18, 1 - pcbD / 2 + 0.05]

    // ---- parts
    const physical = config.parts.filter((p) => parts.find((s) => s.id === p.part)?.interface !== 'Internal')
    let slot = 0
    let pinIx = 0
    const stripMeshes: { inst: THREE.InstancedMesh; partId: string; n: number; light: THREE.PointLight }[] = []
    const stripCount = physical.filter((p) => parts.find((s) => s.id === p.part)?.interface === 'LedStrip').length
    if (stripCount > 0) {
      box(0.35, 0.05, 0.25, mat(0x1d4fa8), -0.4, 0.05, -0.4)
      box(0.18, 0.06, 0.12, mat(0x111111), -0.4, 0.1, -0.4)
      label(plan.bom.find((b) => /74AHCT125|level shift/i.test(`${b.name} ${b.spec}`))?.ref || 'U7', '74AHCT125 level shifter', new THREE.Vector3(-0.4, 0.5, -0.4))
    }
    let stripRow = 0
    for (const p of physical) {
      const spec = parts.find((s) => s.id === p.part)!
      const sigPins = Object.values(p.pins)
      if (spec.interface === 'LedStrip') {
        const plan1 = plan.strips.find((s) => s.partId === p.id)
        if (!plan1) continue
        const z = -4 - stripRow * 1.6
        stripRow++
        const visualLen = Math.min(18, 3 + plan1.lengthM * 2.4)
        const x0 = -6
        box(visualLen, 0.03, 0.22, mat(0xf2f2f2, { roughness: 0.8 }), x0 + visualLen / 2, 0.02, z)
        const n = Math.min(300, plan1.leds)
        const ledG = new THREE.BoxGeometry(Math.min(0.12, (visualLen / n) * 0.6), 0.05, 0.12)
        const ledM = new THREE.MeshBasicMaterial({ color: 0xffffff })
        disposables.push(ledG, ledM)
        const inst = new THREE.InstancedMesh(ledG, ledM, n)
        const m4 = new THREE.Matrix4()
        for (let i = 0; i < n; i++) {
          m4.setPosition(x0 + ((i + 0.5) * visualLen) / n, 0.06, z)
          inst.setMatrixAt(i, m4)
          inst.setColorAt(i, new THREE.Color(0x222222))
        }
        scene.add(inst)
        const light = new THREE.PointLight(0xffffff, 0, 8, 1.5)
        light.position.set(x0 + visualLen / 2, 1.2, z + 0.8)
        scene.add(light)
        stripMeshes.push({ inst, partId: p.id, n, light })
        label(p.name || spec.name, `${plan1.chip} · ${plan1.leds} LEDs · ${plan1.lengthM} m · ${fmtAmps(plan1.peakA)} peak`, new THREE.Vector3(x0 + visualLen / 2, 0.5, z - 0.4))
        // Data: MCU → level shifter → 330 Ω → first pixel.
        const pin = pinAt(pinIx++)
        run(pin, [-0.55, 0.1, -0.4], DATA, 0.5, 0.025)
        run([-0.25, 0.1, -0.4], [x0 + 0.05, 0.05, z + 0.08], DATA, Math.min(1.2, 0.3 + plan1.lengthM * 0), 0.025)
        // Power feeds with a fuse and a 1000 µF cap at each.
        const stripRail = plan1.volts >= 11 ? (c12 ? c12 : { plus: srcPlus, minus: srcMinus }) : srcV <= 5.5 ? { plus: srcPlus, minus: srcMinus } : (c5 ?? { plus: srcPlus, minus: srcMinus })
        plan1.feedAtM.forEach((at, i) => {
          const fx = x0 + 0.1 + (at / plan1.lengthM) * visualLen
          const fz = z + 0.35
          run(stripRail.plus, [fx, 0.05, z - 0.05], RED, 1 + i * 0.15, 0.045)
          run(stripRail.minus, [fx + 0.12, 0.05, z + 0.05], BLACK, 0.9 + i * 0.15, 0.045)
          const fuse = box(0.28, 0.12, 0.12, mat(0xff4b3a, { transparent: true, opacity: 0.85 }), fx - 0.6, 0.35, fz)
          fuse.rotation.y = 0.4
          cyl(0.09, 0.22, mat(0x1b1f6a), fx + 0.35, 0.12, z + 0.32)
          if (i > 0 || plan1.feeds > 1) label(`Feed ${i + 1}`, `${plan1.fuse} fuse · ${withMm2(plan1.feedWire)}`, new THREE.Vector3(fx, 0.75, fz), 'small')
        })
        continue
      }
      const col = slot % 3
      const row = Math.floor(slot / 3)
      slot++
      const x = 1.2 + col * 1.5
      const z = 0.2 + row * 1.5
      const g = new THREE.Group()
      g.position.set(x, 0, z)
      scene.add(g)
      const pcb = spec.interface === 'Relay' ? 0x1d4fa8 : spec.i2cAddress != null ? 0x5b2a86 : 0x1d4fa8
      box(0.7, 0.04, 0.55, mat(pcb), 0, 0.05, 0, g)
      switch (spec.id) {
        case 'hc-sr501': case 'am312': {
          const dg = new THREE.SphereGeometry(0.25, 20, 12, 0, Math.PI * 2, 0, Math.PI / 2)
          disposables.push(dg)
          const dome = new THREE.Mesh(dg, mat(0xf4f4f0, { roughness: 0.3, transparent: true, opacity: 0.92 }))
          dome.position.y = 0.07
          g.add(dome)
          break
        }
        case 'dht22': box(0.4, 0.45, 0.12, mat(0xf2f2f2), 0, 0.3, 0, g); break
        case 'relay': box(0.38, 0.32, 0.3, mat(0x2366d1), -0.1, 0.23, 0, g); box(0.15, 0.15, 0.3, mat(0x1d7a3a), 0.25, 0.14, 0, g); break
        case 'ds18b20': {
          const probe = cyl(0.05, 0.5, mat(0xc8ccd2, { metalness: 0.9 }), 0, 0.08, 0.6, g)
          probe.rotation.x = Math.PI / 2
          break
        }
        case 'soil': box(0.12, 0.03, 0.9, mat(0x1d4fa8), -0.15, 0.05, 0.6, g); box(0.12, 0.03, 0.9, mat(0x1d4fa8), 0.15, 0.05, 0.6, g); break
        case 'reed': box(0.4, 0.12, 0.12, mat(0xffffff), -0.1, 0.1, 0, g); box(0.4, 0.12, 0.12, mat(0xffffff), -0.1, 0.1, 0.25, g); break
        case 'button': box(0.25, 0.12, 0.25, mat(0x222222), 0, 0.12, 0, g); cyl(0.07, 0.08, mat(0xd8392b), 0, 0.22, 0, g); break
        case 'ld2410': box(0.4, 0.04, 0.3, mat(0x101010), 0, 0.09, 0, g); break
        default: box(0.22, 0.06, 0.22, mat(0x111111), 0, 0.1, 0, g)
      }
      label(p.name || spec.name, spec.name.split(' (')[0], new THREE.Vector3(x, 0.75, z))
      const color = spec.interface === 'I2c' ? SIG : DATA
      sigPins.forEach((_, i) => run(pinAt(pinIx++), [x - 0.3 + i * 0.12, 0.08, z - 0.25], color, 0.5, 0.022))
      run([-2 + pcbW / 2 - 0.1, 0.18, 1 - pcbD / 2 + 0.05], [x + 0.2, 0.08, z - 0.25], spec.supply === '5V' || spec.interface === 'Relay' ? RED : 0xff9a3c, 0.45, 0.022)
    }

    // Frame the build: everything except the bench and grid.
    const fit = new THREE.Box3()
    scene.traverse((o) => { if ((o as THREE.Mesh).isMesh && o !== bench) fit.expandByObject(o) })
    if (!fit.isEmpty()) {
      const c = fit.getCenter(new THREE.Vector3())
      const size = fit.getSize(new THREE.Vector3())
      const vfov = THREE.MathUtils.degToRad(camera.fov)
      const hfov = 2 * Math.atan(Math.tan(vfov / 2) * camera.aspect)
      const dist = Math.max((size.x / 2) / Math.tan(hfov / 2), (size.z / 2) / Math.tan(vfov / 2), 5) * 1.18
      controls.target.copy(c)
      camera.position.copy(c).add(new THREE.Vector3(0.06, 0.8, 0.62).normalize().multiplyScalar(dist))
    }

    /** Screen-space pass: project each label, then nudge overlapping ones apart and keep all inside the stage. */
    const proj = new THREE.Vector3()
    let layoutKey = ''
    const layout = () => {
      const w = width(), h = height()
      const key = `${w}x${h}|${labelsRef.current}|${camera.matrixWorld.elements.map((v) => v.toFixed(3)).join(',')}`
      if (key === layoutKey) return
      const shown = labelObjs.filter((l) => l.visible && l.element.style.display !== 'none')
      const boxes: ScreenBox[] = []
      const els: HTMLElement[] = []
      for (const l of shown) {
        const lw = l.element.offsetWidth, lh = l.element.offsetHeight
        if (!lw || !lh) return // not laid out yet: try again next frame
        l.getWorldPosition(proj).project(camera)
        const sx = (proj.x * 0.5 + 0.5) * w
        const sy = (-proj.y * 0.5 + 0.5) * h
        boxes.push({ x: sx - l.center.x * lw, y: sy - l.center.y * lh, w: lw, h: lh })
        els.push(l.element.firstElementChild as HTMLElement)
      }
      layoutKey = key
      layoutLabels(boxes, { width: w, height: h }, { margin: 6, gap: 3 }).forEach((p, i) => {
        els[i].style.transform = `translate(${(p.x - boxes[i].x).toFixed(1)}px, ${(p.y - boxes[i].y).toFixed(1)}px)`
      })
    }

    // ---- render loop
    let frame = 0
    const color = new THREE.Color()
    const tick = () => {
      frame = requestAnimationFrame(tick)
      controls.update()
      for (const s of stripMeshes) {
        const plan1 = plan.strips.find((x) => x.partId === s.partId)!
        const st = live.current.device ? stripState(live.current.device, s.partId) : { on: true, level: live.current.preview, color: [live.current.preview, live.current.preview, live.current.preview] as [number, number, number] }
        const prof = stripProfile(plan1, st.level, s.n - 1)
        for (let i = 0; i < s.n; i++) {
          const v = prof[i]?.v ?? plan1.volts
          const [tr, tg, tb] = ledTint(v, plan1.volts)
          color.setRGB(0.08 + st.color[0] * tr, 0.08 + st.color[1] * tg, 0.08 + st.color[2] * tb)
          s.inst.setColorAt(i, color)
        }
        if (s.inst.instanceColor) s.inst.instanceColor.needsUpdate = true
        s.light.intensity = st.on ? 6 * st.level : 0
        s.light.color.setRGB(st.color[0] || 1, st.color[1] || 1, st.color[2] || 1)
      }
      for (const l of labelObjs) l.visible = labelsRef.current
      renderer.render(scene, camera)
      labelRenderer.render(scene, camera)
      if (labelsRef.current) layout()
    }
    tick()

    const ro = new ResizeObserver(() => {
      camera.aspect = width() / height()
      camera.updateProjectionMatrix()
      renderer.setSize(width(), height())
      labelRenderer.setSize(width(), height())
    })
    ro.observe(el)

    return () => {
      cancelAnimationFrame(frame)
      ro.disconnect()
      controls.dispose()
      for (const s of stripMeshes) s.inst.dispose()
      for (const d of disposables) d.dispose()
      renderer.dispose()
      for (const l of labelObjs) l.element.remove()
      el.removeChild(renderer.domElement)
      el.removeChild(labelRenderer.domElement)
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [key])

  return (
    <div className="build3d">
      <div className="build3d-stage" ref={host} />
      {failed && <p className="hint">{failed}</p>}
      <div className="build3d-bar small">
        <span className="muted">Drag to orbit, scroll to zoom.</span>
        <label className="check"><input type="checkbox" checked={labels} onChange={(e) => setLabels(e.target.checked)} /> Labels</label>
        {!device && plan.strips.length > 0 && (
          <label className="row">Preview brightness
            <input type="range" min={0} max={1} step={0.05} value={preview} onChange={(e) => setPreview(+e.target.value)} aria-label="Preview brightness" />
            <span className="mono">{Math.round(preview * 100)}%</span>
          </label>
        )}
        {device && plan.strips.length > 0 && <span className="muted">The strip shows what the device is doing right now. Turn it on full white from the hub to see the sag.</span>}
      </div>
    </div>
  )
}
