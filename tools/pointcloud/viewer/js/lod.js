// Level-of-detail streaming for the random-priority quadtree written by prepare.py.
//
// Every node is a uniform random subsample of its square; drawing a node together
// with all its ancestors gives a uniform sample whose density grows with depth.
// Each frame the tree is walked from the root in order of projected screen size
// (nearest/biggest first).  Loaded nodes are drawn and their children considered
// while the point budget lasts; nodes that are wanted but not loaded are queued
// and fetched a few at a time.  Nothing here waits on the network.
import * as THREE from 'three';

const IDLE = 0, LOADING = 1, LOADED = 2, FAILED = 3;
const MAX_IN_FLIGHT = 6;
const DENSITY_RES = 512;

export class LodCloud {
  constructor(index, baseUrl, material) {
    this.index = index;
    this.baseUrl = baseUrl;
    this.material = material;
    this.group = new THREE.Group();
    this.group.name = 'pointcloud';
    this.version = index.buildId || '';
    this.nodes = index.nodes.map((n, i) => ({
      i, id: n.id, level: n.l, count: n.n, spacing: n.s, parent: n.p, children: n.c,
      box: new THREE.Box3(new THREE.Vector3(n.b[0], n.b[1], n.b[2]), new THREE.Vector3(n.b[3], n.b[4], n.b[5])),
      size: n.b[3] - n.b[0],
      state: IDLE, points: null, lastUsed: -1, priority: 0,
    }));
    this.root = this.nodes[0];
    this.inFlight = 0;
    this.loadedPoints = 0;
    this.visiblePoints = 0;
    this.visibleNodes = [];
    this.frame = 0;
    this.densityKey = '';
    this._frustum = new THREE.Frustum();
    this._m = new THREE.Matrix4();
    this._v = new THREE.Vector3();

    const rb = this.root.box;
    this.densityBox = new THREE.Vector4(rb.min.x, rb.min.y, this.root.size, this.root.spacing);
    this.densityData = new Float32Array(DENSITY_RES * DENSITY_RES);
    const tex = new THREE.DataTexture(this.densityData, DENSITY_RES, DENSITY_RES, THREE.RedFormat, THREE.FloatType);
    tex.minFilter = tex.magFilter = THREE.NearestFilter;
    tex.needsUpdate = true;
    material.uniforms.uDensity.value = tex;
    material.uniforms.uDensityBox.value = this.densityBox;
    this.densityTex = tex;
  }

  get stats() {
    return {
      visiblePoints: this.visiblePoints, visibleNodes: this.visibleNodes.length,
      loadedPoints: this.loadedPoints, inFlight: this.inFlight, total: this.index.pointCount,
    };
  }

  /** @param camera PerspectiveCamera  @param viewportHeight device pixels  @param budget points */
  update(camera, viewportHeight, budget, refinePx = 1.0) {
    this.frame++;
    camera.updateMatrixWorld();
    this._m.multiplyMatrices(camera.projectionMatrix, camera.matrixWorldInverse);
    this._frustum.setFromProjectionMatrix(this._m);
    const camPos = camera.position;
    const projF = viewportHeight / (2 * Math.tan(THREE.MathUtils.degToRad(camera.fov) / 2));

    const heap = new MaxHeap();
    const prio = (node) => {
      const d = node.box.distanceToPoint(camPos);
      node.dist = d;
      node.priority = (node.size * projF) / Math.max(d, 0.01);
      return node.priority;
    };
    if (this._frustum.intersectsBox(this.root.box)) heap.push(this.root, prio(this.root));

    const visible = [];
    const wanted = [];
    let points = 0;
    while (heap.size) {
      const node = heap.pop();
      if (node.state !== LOADED) {
        if (node.state === IDLE) wanted.push(node);
        continue;                       // children need this node first
      }
      if (points + node.count > budget && visible.length) break;
      points += node.count;
      visible.push(node);
      // refine only while the drawn sample is coarser than refinePx on screen
      const spacingPx = (node.spacing * projF) / Math.max(node.dist, 0.01);
      if (spacingPx < refinePx) continue;
      for (const ci of node.children) {
        const c = this.nodes[ci];
        if (this._frustum.intersectsBox(c.box)) heap.push(c, prio(c));
      }
    }

    // show / hide
    for (const n of this.visibleNodes) n.points.visible = false;
    for (const n of visible) {
      n.points.visible = true;
      n.lastUsed = this.frame;
    }
    this.visibleNodes = visible;
    this.visiblePoints = points;

    // request loads, most important first
    for (const n of wanted) {
      if (this.inFlight >= MAX_IN_FLIGHT) break;
      this._load(n);
    }

    this._evict(budget);
    this._updateDensity(visible);
  }

  _url(node) {
    const file = this.index.nodeFile.replace('{id}', node.id);
    return `${this.baseUrl}/${file}${this.version ? '?v=' + this.version : ''}`;
  }

  _load(node) {
    node.state = LOADING;
    this.inFlight++;
    fetch(this._url(node))
      .then((r) => {
        if (!r.ok) throw new Error(`HTTP ${r.status}`);
        return r.arrayBuffer();
      })
      .then((buf) => {
        if (buf.byteLength !== node.count * 20) throw new Error(`size ${buf.byteLength} != ${node.count * 20}`);
        node.points = this._makePoints(buf, node.count, node);
        node.state = LOADED;
        this.loadedPoints += node.count;
      })
      .catch((e) => {
        node.state = FAILED;
        console.warn('node', node.id, 'failed:', e.message);
      })
      .finally(() => { this.inFlight--; });
  }

  _makePoints(buf, n, node) {
    // struct-of-arrays: f32 pos[3n] | u16 intensity[n] | u8 rgb[3n] | u8 class[n] | u8 returns[n] | u8 flags[n]
    const g = new THREE.BufferGeometry();
    g.setAttribute('position', new THREE.BufferAttribute(new Float32Array(buf, 0, 3 * n), 3));
    g.setAttribute('intensity', new THREE.BufferAttribute(new Uint16Array(buf, 12 * n, n), 1));
    g.setAttribute('rgb', new THREE.BufferAttribute(new Uint8Array(buf, 14 * n, 3 * n), 3, true));
    g.setAttribute('classification', new THREE.BufferAttribute(new Uint8Array(buf, 17 * n, n), 1));
    g.setAttribute('returns', new THREE.BufferAttribute(new Uint8Array(buf, 18 * n, n), 1));
    g.setAttribute('flags', new THREE.BufferAttribute(new Uint8Array(buf, 19 * n, n), 1));
    g.boundingBox = node.box.clone();
    g.boundingSphere = node.box.getBoundingSphere(new THREE.Sphere());
    const p = new THREE.Points(g, this.material);
    p.frustumCulled = false;            // culling is done per node in update()
    p.matrixAutoUpdate = false;
    p.visible = false;
    p.name = node.id;
    this.group.add(p);
    return p;
  }

  _evict(budget) {
    const cap = budget * 1.6 + 2e6;
    if (this.loadedPoints <= cap) return;
    const candidates = this.nodes.filter((n) => n.state === LOADED && n.lastUsed < this.frame);
    candidates.sort((a, b) => a.lastUsed - b.lastUsed || b.level - a.level);
    for (const n of candidates) {
      if (this.loadedPoints <= cap) break;
      this.group.remove(n.points);
      n.points.geometry.dispose();
      n.points = null;
      n.state = IDLE;
      this.loadedPoints -= n.count;
    }
  }

  // Grid over the root square holding the spacing of the finest drawn node at each
  // cell; the vertex shader reads it to size points (ancestors' points included).
  _updateDensity(visible) {
    let key = visible.length + ':';
    for (const n of visible) key += n.i + ',';
    if (key === this.densityKey) return;
    this.densityKey = key;
    const d = this.densityData;
    d.fill(0);
    const sorted = visible.slice().sort((a, b) => a.level - b.level);
    const res = DENSITY_RES;
    const x0 = this.densityBox.x, y0 = this.densityBox.y, cell = this.densityBox.z / res;
    for (const n of sorted) {
      const c0 = Math.max(0, Math.floor((n.box.min.x - x0) / cell + 1e-6));
      const r0 = Math.max(0, Math.floor((n.box.min.y - y0) / cell + 1e-6));
      const c1 = Math.min(res, Math.max(c0 + 1, Math.ceil((n.box.max.x - x0) / cell - 1e-6)));
      const r1 = Math.min(res, Math.max(r0 + 1, Math.ceil((n.box.max.y - y0) / cell - 1e-6)));
      for (let r = r0; r < r1; r++) d.fill(n.spacing, r * res + c0, r * res + c1);
    }
    this.densityTex.needsUpdate = true;
  }

  dispose() {
    for (const n of this.nodes) {
      if (n.points) n.points.geometry.dispose();
    }
    this.group.clear();
  }
}

class MaxHeap {
  constructor() { this.items = []; this.keys = []; }
  get size() { return this.items.length; }
  push(item, key) {
    const it = this.items, k = this.keys;
    let i = it.length;
    it.push(item); k.push(key);
    while (i > 0) {
      const p = (i - 1) >> 1;
      if (k[p] >= key) break;
      it[i] = it[p]; k[i] = k[p];
      i = p;
    }
    it[i] = item; k[i] = key;
  }
  pop() {
    const it = this.items, k = this.keys;
    const top = it[0];
    const lastItem = it.pop(), lastKey = k.pop();
    const n = it.length;
    if (n) {
      let i = 0;
      for (;;) {
        let c = 2 * i + 1;
        if (c >= n) break;
        if (c + 1 < n && k[c + 1] > k[c]) c++;
        if (k[c] <= lastKey) break;
        it[i] = it[c]; k[i] = k[c];
        i = c;
      }
      it[i] = lastItem; k[i] = lastKey;
    }
    return top;
  }
}
