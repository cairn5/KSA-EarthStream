// Picking from the rendered depth (alpha of the scene target holds log2 view depth)
// and a two-click distance / height-difference tool.
import * as THREE from 'three';

/**
 * Pick the world position under a CSS-pixel location by reading a small window of
 * the scene render target.  Returns a Vector3 (local coords) or null.
 */
export function pickPoint(renderer, target, camera, cssX, cssY, radiusPx = 6) {
  const dpr = renderer.getPixelRatio();
  const W = target.width, H = target.height;
  const cx = Math.round(cssX * dpr), cy = Math.round(H - 1 - cssY * dpr);
  const r = Math.round(radiusPx * dpr);
  const x0 = Math.max(0, cx - r), y0 = Math.max(0, cy - r);
  const w = Math.min(W, cx + r + 1) - x0, h = Math.min(H, cy + r + 1) - y0;
  if (w <= 0 || h <= 0) return null;
  const isFloat = target.texture.type === THREE.FloatType;
  const buf = isFloat ? new Float32Array(w * h * 4) : new Uint16Array(w * h * 4);
  renderer.readRenderTargetPixels(target, x0, y0, w, h, buf);
  let best = null, bestD2 = Infinity;
  for (let j = 0; j < h; j++) {
    for (let i = 0; i < w; i++) {
      const raw = buf[(j * w + i) * 4 + 3];
      const a = isFloat ? raw : THREE.DataUtils.fromHalfFloat(raw);
      if (!(a > 0)) continue;
      const dx = x0 + i - cx, dy = y0 + j - cy;
      const d2 = dx * dx + dy * dy;
      if (d2 < bestD2) { bestD2 = d2; best = { px: x0 + i, py: y0 + j, a }; }
    }
  }
  if (!best) return null;
  const viewZ = Math.pow(2, best.a - 16);
  const ndcX = ((best.px + 0.5) / W) * 2 - 1;
  const ndcY = ((best.py + 0.5) / H) * 2 - 1;
  const t = Math.tan(THREE.MathUtils.degToRad(camera.fov) / 2);
  const v = new THREE.Vector3(ndcX * t * camera.aspect * viewZ, ndcY * t * viewZ, -viewZ);
  return v.applyMatrix4(camera.matrixWorld);
}

export class MeasureTool {
  constructor(overlayScene, labelEl) {
    this.scene = overlayScene;
    this.label = labelEl;
    this.points = [];
    this.markers = [];
    const mGeo = new THREE.SphereGeometry(1, 16, 12);
    this.markerMat = new THREE.MeshBasicMaterial({ color: 0xffd400, depthTest: false, transparent: true });
    this.markerGeo = mGeo;
    this.lineMat = new THREE.LineBasicMaterial({ color: 0xffd400, depthTest: false, transparent: true });
    this.helperMat = new THREE.LineDashedMaterial({ color: 0x66ccff, depthTest: false, transparent: true, dashSize: 1, gapSize: 0.6 });
    this.line = null;
    this.helper = null;
    this.result = null;
  }

  clear() {
    for (const m of this.markers) this.scene.remove(m);
    if (this.line) this.scene.remove(this.line);
    if (this.helper) this.scene.remove(this.helper);
    this.markers = [];
    this.points = [];
    this.line = this.helper = null;
    this.result = null;
    this.label.style.display = 'none';
  }

  add(p) {
    if (this.points.length >= 2) this.clear();
    this.points.push(p.clone());
    const m = new THREE.Mesh(this.markerGeo, this.markerMat);
    m.position.copy(p);
    m.renderOrder = 10;
    this.scene.add(m);
    this.markers.push(m);
    if (this.points.length === 2) {
      const [a, b] = this.points;
      this.line = new THREE.Line(new THREE.BufferGeometry().setFromPoints([a, b]), this.lineMat);
      this.line.renderOrder = 9;
      this.scene.add(this.line);
      // dashed helper: horizontal leg then vertical leg
      const corner = new THREE.Vector3(b.x, b.y, a.z);
      this.helper = new THREE.Line(new THREE.BufferGeometry().setFromPoints([a, corner, b]), this.helperMat);
      this.helper.computeLineDistances();
      this.helper.renderOrder = 8;
      this.scene.add(this.helper);
      const dx = b.x - a.x, dy = b.y - a.y, dz = b.z - a.z;
      const horiz = Math.hypot(dx, dy);
      this.result = {
        distance: Math.hypot(horiz, dz), horizontal: horiz, dz,
        bearing: (Math.atan2(dx, dy) * 180 / Math.PI + 360) % 360,
        slope: horiz > 1e-6 ? Math.atan2(dz, horiz) * 180 / Math.PI : 90,
      };
    }
    return this.result;
  }

  /** keep markers a constant on-screen size and place the HTML label */
  update(camera, width, height) {
    const t = Math.tan(THREE.MathUtils.degToRad(camera.fov) / 2);
    for (const m of this.markers) {
      const d = m.position.distanceTo(camera.position);
      m.scale.setScalar(Math.max(d * t * 2 * 5 / height, 0.02));   // ~5 px radius
    }
    if (this.helper) {
      const d = this.points[0].distanceTo(camera.position);
      this.helperMat.dashSize = Math.max(d * 0.01, 0.05);
      this.helperMat.gapSize = this.helperMat.dashSize * 0.6;
    }
    if (!this.result) {
      this.label.style.display = 'none';
      return;
    }
    const mid = this.points[0].clone().add(this.points[1]).multiplyScalar(0.5).project(camera);
    if (mid.z > 1 || mid.z < -1) {
      this.label.style.display = 'none';
      return;
    }
    const r = this.result;
    this.label.style.display = 'block';
    this.label.style.left = `${((mid.x + 1) / 2) * width}px`;
    this.label.style.top = `${((1 - mid.y) / 2) * height}px`;
    this.label.textContent = `${r.distance.toFixed(2)} m   Δz ${r.dz >= 0 ? '+' : ''}${r.dz.toFixed(2)} m`;
  }
}
