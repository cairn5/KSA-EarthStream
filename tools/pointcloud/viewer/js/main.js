// Starbase lidar viewer: wiring of renderer, camera, LOD streaming, UI and tools.
import * as THREE from 'three';
import { OrbitControls } from 'three/addons/controls/OrbitControls.js';
import { LodCloud } from './lod.js';
import {
  COLOR_MODES, SIZE_MODES, CLASS_GROUPS, CLASS_COLORS,
  createPointMaterial, createEdlPass, updateClassTexture,
} from './materials.js';
import { pickPoint, MeasureTool } from './measure.js';

const $ = (id) => document.getElementById(id);
const params = new URLSearchParams(location.search);
const DATASET = params.get('data') || 'starbase';
const BASE = `data/${encodeURIComponent(DATASET)}`;

// ------------------------------------------------------------------ renderer

const renderer = new THREE.WebGLRenderer({ antialias: false, powerPreference: 'high-performance' });
renderer.setPixelRatio(Math.min(window.devicePixelRatio, 2));
renderer.setSize(innerWidth, innerHeight);
document.body.prepend(renderer.domElement);

const floatOk = renderer.extensions.has('EXT_color_buffer_float');
const sceneTarget = new THREE.WebGLRenderTarget(1, 1, {
  type: floatOk ? THREE.FloatType : THREE.HalfFloatType,
  format: THREE.RGBAFormat,
  minFilter: THREE.NearestFilter,
  magFilter: THREE.NearestFilter,
  depthBuffer: true,
  generateMipmaps: false,
});

const scene = new THREE.Scene();
const overlay = new THREE.Scene();
const camera = new THREE.PerspectiveCamera(60, innerWidth / innerHeight, 0.3, 40000);
camera.up.set(0, 0, 1);                     // data is z-up (local ENU-ish UTM frame)

const controls = new OrbitControls(camera, renderer.domElement);
controls.enableDamping = true;
controls.dampingFactor = 0.12;
controls.screenSpacePanning = false;        // pan across the ground plane
controls.zoomToCursor = true;
controls.minDistance = 0.5;
controls.maxDistance = 30000;
controls.maxPolarAngle = Math.PI * 0.995;

const material = createPointMaterial();
const edl = createEdlPass();
edl.material.uniforms.tScene.value = sceneTarget.texture;
const measure = new MeasureTool(overlay, $('measureLabel'));

let cloud = null;
let index = null;

function resize() {
  renderer.setSize(innerWidth, innerHeight);
  camera.aspect = innerWidth / innerHeight;
  camera.updateProjectionMatrix();
  const w = Math.floor(innerWidth * renderer.getPixelRatio());
  const h = Math.floor(innerHeight * renderer.getPixelRatio());
  sceneTarget.setSize(w, h);
  edl.material.uniforms.uTexel.value.set(1 / w, 1 / h);
}
addEventListener('resize', resize);
resize();

// ------------------------------------------------------------------ state + UI

const state = {
  colorMode: 0, sizeMode: 0, budget: 8e6, refinePx: 1.0,
  groups: CLASS_GROUPS.map((g) => g.on),
  measuring: false, flySpeed: 44,
};

function bindRange(id, fmt, onInput) {
  const el = $(id), out = $(id + 'V');
  const fire = () => {
    const v = parseFloat(el.value);
    if (out) out.textContent = fmt(v);
    onInput(v);
  };
  el.addEventListener('input', fire);
  fire();
  return el;
}

function setupUi() {
  $('title').textContent = index.name;
  const ga = index.groundMedianZ;
  $('subtitle').textContent =
    `${(index.pointCount / 1e6).toFixed(1)} M points, ${index.nodes.length} LOD nodes\n` +
    `${index.crs.horizontal.split(' (')[0]} / NAVD88, origin E ${index.origin[0]} N ${index.origin[1]}` +
    (ga != null ? `, ground median ${ga.toFixed(2)} m` : '');

  // presets
  const pres = $('presets');
  index.presets.forEach((p, i) => {
    const b = document.createElement('button');
    b.textContent = `${i + 1} ${p.name}`;
    b.onclick = () => flyTo(p);
    pres.appendChild(b);
  });

  // colour
  const cm = $('colorMode');
  COLOR_MODES.forEach((m, i) => cm.add(new Option(m, i)));
  cm.onchange = () => setColorMode(parseInt(cm.value, 10));

  const z0 = Math.floor(index.zRange[0]) - 2;
  const z1 = Math.max(Math.ceil(index.zRange[1]) + 10, 200);
  for (const id of ['rampMin', 'rampMax']) Object.assign($(id), { min: z0, max: z1, step: 0.5 });
  $('rampMin').value = Math.floor((ga ?? index.zRange[0]) - 1);
  $('rampMax').value = Math.min(z1, 60);
  bindRange('rampMin', (v) => v.toFixed(1), (v) => { material.uniforms.uRamp.value.x = v; });
  bindRange('rampMax', (v) => v.toFixed(1), (v) => { material.uniforms.uRamp.value.y = v; });

  // classes
  const box = $('classes');
  const hist = index.classHistogram;
  const listed = new Set(CLASS_GROUPS.flatMap((g) => g.classes || []));
  CLASS_GROUPS.forEach((g, gi) => {
    const codes = g.classes || Object.keys(hist).map(Number).filter((c) => !listed.has(c));
    const count = codes.reduce((s, c) => s + (hist[c] || 0), 0);
    if (!count) return;
    const lab = document.createElement('label');
    const cb = document.createElement('input');
    cb.type = 'checkbox';
    cb.checked = state.groups[gi];
    cb.onchange = () => { state.groups[gi] = cb.checked; updateClassTexture(material, state.groups); };
    const sw = document.createElement('span');
    sw.className = 'swatch';
    const col = CLASS_COLORS[codes[0]] || [0.6, 0.6, 0.6];
    sw.style.background = `rgb(${col.map((v) => Math.round(v * 255)).join(',')})`;
    const names = codes.filter((c) => hist[c]).map((c) => `${c} ${index.classNames[c] || ''}`).join(', ');
    lab.title = names;
    lab.append(cb, sw, ` ${g.name}`);
    const cnt = document.createElement('span');
    cnt.className = 'count';
    cnt.textContent = fmtCount(count);
    box.append(lab, cnt);
  });
  updateClassTexture(material, state.groups);

  // clip
  for (const id of ['clipLo', 'clipHi']) Object.assign($(id), { min: z0, max: z1, step: 0.5 });
  $('clipLo').value = z0;
  $('clipHi').value = z1;
  bindRange('clipLo', (v) => (v <= z0 ? 'off' : v.toFixed(1)), (v) => {
    material.uniforms.uZClip.value.x = v <= z0 ? -1e6 : v;
  });
  bindRange('clipHi', (v) => (v >= z1 ? 'off' : v.toFixed(1)), (v) => {
    material.uniforms.uZClip.value.y = v >= z1 ? 1e6 : v;
  });

  // points
  bindRange('budget', (v) => `${v.toFixed(1)} M`, (v) => { state.budget = v * 1e6; });
  const sm = $('sizeMode');
  SIZE_MODES.forEach((m, i) => sm.add(new Option(m, i)));
  sm.onchange = () => { state.sizeMode = material.uniforms.uSizeMode.value = parseInt(sm.value, 10); };
  bindRange('pointSize', (v) => v.toFixed(2), (v) => { material.uniforms.uPointSize.value = v; });
  bindRange('maxPx', (v) => `${v} px`, (v) => { material.uniforms.uPxClamp.value.y = v; });
  bindRange('refine', (v) => `${v.toFixed(1)} px`, (v) => { state.refinePx = v; });

  // EDL
  $('edlOn').onchange = () => { edl.material.uniforms.uEnabled.value = $('edlOn').checked; };
  bindRange('edlStrength', (v) => v.toFixed(2), (v) => { edl.material.uniforms.uStrength.value = v; });
  bindRange('edlRadius', (v) => v.toFixed(1), (v) => { edl.material.uniforms.uRadius.value = v; });

  bindRange('flySpeed', (v) => `${speedFromSlider(v).toFixed(0)} m/s`, (v) => { state.flySpeed = speedFromSlider(v); });

  $('measureBtn').onclick = () => setMeasuring(!state.measuring);
  $('measureClear').onclick = () => { measure.clear(); $('measureOut').textContent = ''; };

  material.uniforms.uIntRange.value.set(index.intensityRange[0], index.intensityRange[1]);
  setColorMode(0);
}

const speedFromSlider = (v) => 2 * Math.pow(10, v * 3);
const fmtCount = (n) => (n >= 1e6 ? `${(n / 1e6).toFixed(1)}M` : n >= 1e3 ? `${(n / 1e3).toFixed(0)}k` : `${n}`);

const LEGENDS = [
  'NOAA 2022 25 cm ortho sampled at each point; grey-blue = outside the ortho tile',
  'Height above NAVD88 (set range below)',
  'ASPRS classes, colours as swatches below',
  'Return intensity, 1-99 % stretch',
  'grey single  /  green first  /  yellow middle  /  orange last of many',
];

function setColorMode(m) {
  state.colorMode = m;
  material.uniforms.uColorMode.value = m;
  $('colorMode').value = m;
  $('colorLegend').textContent = LEGENDS[m];
  const ramp = m === 1 ? '' : 'none';
  $('rampMinRow').style.display = ramp;
  $('rampMaxRow').style.display = ramp;
}

function setMeasuring(on) {
  state.measuring = on;
  $('measureBtn').classList.toggle('active', on);
  renderer.domElement.style.cursor = on ? 'crosshair' : '';
}

// ------------------------------------------------------------------ camera moves

let tween = null;
function flyTo(preset, seconds = 1.2) {
  tween = {
    t: 0, dur: seconds,
    p0: camera.position.clone(), t0: controls.target.clone(),
    p1: new THREE.Vector3(...preset.position), t1: new THREE.Vector3(...preset.target),
  };
}

function setOrbitCentre(p) {
  const offset = camera.position.clone().sub(controls.target);
  tween = { t: 0, dur: 0.5, p0: camera.position.clone(), t0: controls.target.clone(),
    p1: p.clone().add(offset.setLength(Math.min(offset.length(), camera.position.distanceTo(p)))), t1: p.clone() };
}

const keys = new Set();
addEventListener('keydown', (e) => {
  if (e.target.tagName === 'INPUT' || e.target.tagName === 'SELECT') {
    if (e.target.type === 'range' || e.target.type === 'checkbox') e.target.blur(); else return;
  }
  const k = e.key.toLowerCase();
  keys.add(e.code);
  if (k === 'm') setMeasuring(!state.measuring);
  else if (k === 'escape') { measure.clear(); $('measureOut').textContent = ''; setMeasuring(false); }
  else if (k === 'h') $('panel').classList.toggle('hidden');
  else if (k === 'c') setColorMode((state.colorMode + 1) % COLOR_MODES.length);
  else if (/^[1-9]$/.test(k) && index && index.presets[+k - 1]) flyTo(index.presets[+k - 1]);
  if (['KeyW', 'KeyA', 'KeyS', 'KeyD', 'KeyQ', 'KeyE'].includes(e.code)) tween = null;
});
addEventListener('keyup', (e) => keys.delete(e.code));
addEventListener('blur', () => keys.clear());

const _fwd = new THREE.Vector3(), _right = new THREE.Vector3(), _move = new THREE.Vector3();
function fly(dt) {
  const f = (keys.has('KeyW') ? 1 : 0) - (keys.has('KeyS') ? 1 : 0);
  const r = (keys.has('KeyD') ? 1 : 0) - (keys.has('KeyA') ? 1 : 0);
  const u = (keys.has('KeyE') ? 1 : 0) - (keys.has('KeyQ') ? 1 : 0);
  if (!f && !r && !u) return;
  camera.getWorldDirection(_fwd);
  _right.crossVectors(_fwd, camera.up).normalize();
  let speed = state.flySpeed;
  if (keys.has('ShiftLeft') || keys.has('ShiftRight')) speed *= 5;
  if (keys.has('AltLeft') || keys.has('AltRight')) speed *= 0.2;
  _move.set(0, 0, 0).addScaledVector(_fwd, f).addScaledVector(_right, r).addScaledVector(camera.up, u);
  _move.normalize().multiplyScalar(speed * dt);
  camera.position.add(_move);
  controls.target.add(_move);
}

// ------------------------------------------------------------------ picking

let down = null;
renderer.domElement.addEventListener('pointerdown', (e) => { down = { x: e.clientX, y: e.clientY, b: e.button }; });
renderer.domElement.addEventListener('pointerup', (e) => {
  if (!down || down.b !== 0 || Math.hypot(e.clientX - down.x, e.clientY - down.y) > 4) return;
  const p = pickPoint(renderer, sceneTarget, camera, e.clientX, e.clientY);
  if (!p) return;
  $('pickOut').textContent = 'picked  ' + describe(p);
  if (state.measuring) {
    const r = measure.add(p);
    if (r) {
      $('measureOut').textContent =
        `distance    ${r.distance.toFixed(2)} m\n` +
        `horizontal  ${r.horizontal.toFixed(2)} m\n` +
        `height diff ${r.dz >= 0 ? '+' : ''}${r.dz.toFixed(2)} m\n` +
        `bearing     ${r.bearing.toFixed(1)} deg   slope ${r.slope.toFixed(1)} deg`;
    } else {
      $('measureOut').textContent = 'click the second point';
    }
  }
});
renderer.domElement.addEventListener('dblclick', (e) => {
  if (state.measuring) return;
  const p = pickPoint(renderer, sceneTarget, camera, e.clientX, e.clientY);
  if (p) setOrbitCentre(p);
});

function describe(p) {
  const o = index.origin;
  return `E ${(p.x + o[0]).toFixed(2)}  N ${(p.y + o[1]).toFixed(2)}  h ${(p.z + o[2]).toFixed(2)} m`;
}

// ------------------------------------------------------------------ loop

const clock = new THREE.Clock();
let fpsFrames = 0, fpsTime = 0, fps = 0;
const _dir = new THREE.Vector3();

function frame() {
  requestAnimationFrame(frame);
  const dt = Math.min(clock.getDelta(), 0.1);
  fpsFrames++; fpsTime += dt;
  if (fpsTime >= 0.5) { fps = fpsFrames / fpsTime; fpsFrames = 0; fpsTime = 0; }

  if (tween) {
    tween.t += dt;
    const a = Math.min(tween.t / tween.dur, 1);
    const s = a * a * (3 - 2 * a);
    camera.position.lerpVectors(tween.p0, tween.p1, s);
    controls.target.lerpVectors(tween.t0, tween.t1, s);
    if (a >= 1) tween = null;
  }
  fly(dt);
  controls.update();

  // keep the near plane useful: close-ups get a small near distance
  const dist = camera.position.distanceTo(controls.target);
  camera.near = THREE.MathUtils.clamp(dist * 0.002, 0.05, 5);
  camera.updateProjectionMatrix();

  const vpH = sceneTarget.height;
  material.uniforms.uProj.value = vpH / (2 * Math.tan(THREE.MathUtils.degToRad(camera.fov) / 2));
  if (cloud) cloud.update(camera, vpH, state.budget, state.refinePx);

  renderer.setRenderTarget(sceneTarget);
  renderer.setClearColor(0x000000, 0);
  renderer.clear();
  renderer.render(scene, camera);
  renderer.setRenderTarget(null);
  renderer.render(edl.scene, edl.camera);
  measure.update(camera, innerWidth, innerHeight);
  renderer.autoClear = false;
  renderer.render(overlay, camera);
  renderer.autoClear = true;

  updateHud(dist);
}

let hudTimer = 0;
function updateHud(dist) {
  camera.getWorldDirection(_dir);
  const heading = Math.atan2(_dir.x, _dir.y);
  $('compassNeedle').style.transform = `rotate(${-heading}rad)`;
  if (performance.now() - hudTimer < 200 || !cloud) return;
  hudTimer = performance.now();
  const s = cloud.stats;
  const o = index.origin;
  const c = camera.position;
  $('hud').textContent =
    `FPS        ${fps.toFixed(0)}\n` +
    `points     ${(s.visiblePoints / 1e6).toFixed(2)} M / ${(state.budget / 1e6).toFixed(1)} M budget\n` +
    `nodes      ${s.visibleNodes} drawn, ${s.inFlight} loading\n` +
    `in memory  ${(s.loadedPoints / 1e6).toFixed(2)} M of ${(s.total / 1e6).toFixed(1)} M\n` +
    `camera     E ${(c.x + o[0]).toFixed(0)} N ${(c.y + o[1]).toFixed(0)} h ${(c.z + o[2]).toFixed(0)} m\n` +
    `heading    ${((heading * 180 / Math.PI + 360) % 360).toFixed(0)} deg, range ${dist.toFixed(0)} m`;
}

// ------------------------------------------------------------------ start

async function start() {
  try {
    const r = await fetch(`${BASE}/index.json`, { cache: 'no-store' });
    if (!r.ok) throw new Error(`HTTP ${r.status} for ${BASE}/index.json - run prepare.py first`);
    index = await r.json();
  } catch (e) {
    $('status').textContent = String(e.message || e);
    return;
  }
  $('status').remove();
  cloud = new LodCloud(index, BASE, material);
  scene.add(cloud.group);
  setupUi();
  const startPreset = index.presets.find((p) => p.name === 'Overview') || index.presets[0];
  camera.position.set(...startPreset.position);
  controls.target.set(...startPreset.target);
  controls.update();
}

start();
frame();
