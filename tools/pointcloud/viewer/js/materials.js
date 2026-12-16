// GPU materials: the point shader and the eye-dome-lighting composite pass.
import * as THREE from 'three';

export const COLOR_MODES = ['True colour (NOAA ortho)', 'Elevation', 'Classification', 'Intensity', 'Return number'];
export const SIZE_MODES = ['Adaptive (LOD spacing)', 'Fixed world size', 'Fixed pixels'];

// ---------------------------------------------------------------- point shader

const pointVertex = /* glsl */ `
precision highp float;
precision highp int;

in vec3 rgb;            // uint8 normalised
in float intensity;     // uint16
in float classification;
in float returns;       // low nibble return number, high nibble number of returns
in float flags;         // bit0: has ortho colour

uniform sampler2D uClassTex;   // 256 x 1: rgb = palette colour, a = visible
uniform sampler2D uDensity;    // R32F grid: sample spacing of the finest drawn LOD level
uniform vec4 uDensityBox;      // x0, y0, size, fallback spacing
uniform int uColorMode;
uniform int uSizeMode;
uniform float uPointSize;
uniform vec2 uPxClamp;         // min / max point size in device pixels
uniform float uProj;           // device pixels per metre at 1 m from the camera
uniform vec2 uZClip;           // hide below / clip above (local z = NAVD88 m)
uniform vec2 uRamp;            // elevation ramp range
uniform vec2 uIntRange;        // intensity stretch

out vec3 vColor;
out float vViewZ;

vec3 ramp(float t) {
  // six-stop ramp: navy, blue, cyan, green, yellow, red, near-white
  t = clamp(t, 0.0, 1.0) * 6.0;
  vec3 c0 = vec3(0.05, 0.05, 0.30);
  vec3 c1 = vec3(0.10, 0.30, 0.95);
  vec3 c2 = vec3(0.10, 0.85, 0.90);
  vec3 c3 = vec3(0.25, 0.85, 0.25);
  vec3 c4 = vec3(0.98, 0.90, 0.20);
  vec3 c5 = vec3(0.95, 0.25, 0.10);
  vec3 c6 = vec3(1.00, 0.92, 0.92);
  if (t < 1.0) return mix(c0, c1, t);
  if (t < 2.0) return mix(c1, c2, t - 1.0);
  if (t < 3.0) return mix(c2, c3, t - 2.0);
  if (t < 4.0) return mix(c3, c4, t - 3.0);
  if (t < 5.0) return mix(c4, c5, t - 4.0);
  return mix(c5, c6, t - 5.0);
}

float intensityGrey() {
  float t = clamp((intensity - uIntRange.x) / max(uIntRange.y - uIntRange.x, 1.0), 0.0, 1.0);
  return pow(t, 0.75);
}

void main() {
  int cls = int(classification + 0.5);
  vec4 cinfo = texelFetch(uClassTex, ivec2(cls, 0), 0);
  if (cinfo.a < 0.5 || position.z < uZClip.x || position.z > uZClip.y) {
    gl_Position = vec4(2.0, 2.0, 2.0, 1.0);   // outside the clip volume: culled
    gl_PointSize = 0.0;
    return;
  }

  vec4 mv = modelViewMatrix * vec4(position, 1.0);
  gl_Position = projectionMatrix * mv;
  vViewZ = max(-mv.z, 1e-3);

  float px;
  if (uSizeMode == 2) {
    px = uPointSize * 2.5;
  } else {
    float world;
    if (uSizeMode == 0) {
      vec2 uv = (position.xy - uDensityBox.xy) / uDensityBox.z;
      float s = texture(uDensity, uv).r;
      world = (s > 0.0 ? s : uDensityBox.w) * 1.1 * uPointSize;
    } else {
      world = 0.3 * uPointSize;
    }
    px = world * uProj / vViewZ;
  }
  gl_PointSize = clamp(px, uPxClamp.x, uPxClamp.y);

  int f = int(flags + 0.5);
  int rv = int(returns + 0.5);
  int rn = rv & 15;
  int nr = rv >> 4;
  if (uColorMode == 0) {
    vColor = ((f & 1) != 0) ? rgb : vec3(intensityGrey()) * vec3(0.85, 0.9, 1.0);
  } else if (uColorMode == 1) {
    vColor = ramp((position.z - uRamp.x) / max(uRamp.y - uRamp.x, 1e-3));
  } else if (uColorMode == 2) {
    vColor = cinfo.rgb;
  } else if (uColorMode == 3) {
    vColor = vec3(intensityGrey());
  } else {
    if (nr <= 1)        vColor = vec3(0.80, 0.80, 0.80);   // single return
    else if (rn == 1)   vColor = vec3(0.20, 0.85, 0.25);   // first of many
    else if (rn >= nr)  vColor = vec3(0.95, 0.30, 0.15);   // last of many
    else                vColor = vec3(0.98, 0.85, 0.20);   // intermediate
  }
}
`;

const pointFragment = /* glsl */ `
precision highp float;
in vec3 vColor;
in float vViewZ;
out vec4 fragColor;
void main() {
  vec2 c = gl_PointCoord * 2.0 - 1.0;
  if (dot(c, c) > 1.0) discard;          // round points
  // alpha carries log2 of the linear view depth for the EDL pass and for picking
  fragColor = vec4(vColor, log2(vViewZ) + 16.0);
}
`;

export function createPointMaterial() {
  const classTex = new THREE.DataTexture(new Uint8Array(256 * 4), 256, 1, THREE.RGBAFormat, THREE.UnsignedByteType);
  classTex.minFilter = classTex.magFilter = THREE.NearestFilter;
  classTex.needsUpdate = true;
  const density = new THREE.DataTexture(new Float32Array(1), 1, 1, THREE.RedFormat, THREE.FloatType);
  density.minFilter = density.magFilter = THREE.NearestFilter;
  density.needsUpdate = true;
  return new THREE.ShaderMaterial({
    glslVersion: THREE.GLSL3,
    vertexShader: pointVertex,
    fragmentShader: pointFragment,
    uniforms: {
      uClassTex: { value: classTex },
      uDensity: { value: density },
      uDensityBox: { value: new THREE.Vector4(0, 0, 1, 1) },
      uColorMode: { value: 0 },
      uSizeMode: { value: 0 },
      uPointSize: { value: 1.0 },
      uPxClamp: { value: new THREE.Vector2(1.5, 40) },
      uProj: { value: 1000 },
      uZClip: { value: new THREE.Vector2(-1e6, 1e6) },
      uRamp: { value: new THREE.Vector2(0, 60) },
      uIntRange: { value: new THREE.Vector2(0, 65535) },
    },
    depthTest: true,
    depthWrite: true,
  });
}

// ---------------------------------------------------------------- EDL composite

const quadVertex = /* glsl */ `
out vec2 vUv;
void main() {
  vUv = uv;
  gl_Position = vec4(position.xy, 0.0, 1.0);
}
`;

// Eye-dome lighting: a pixel is darkened by how far its neighbours (in log depth)
// sit in front of it, which outlines silhouettes and depth steps without normals.
const edlFragment = /* glsl */ `
precision highp float;
uniform sampler2D tScene;
uniform vec2 uTexel;
uniform float uStrength;
uniform float uRadius;
uniform bool uEnabled;
uniform vec3 uBackground;
in vec2 vUv;
out vec4 fragColor;

void main() {
  vec4 c = texture(tScene, vUv);
  if (c.a <= 0.0) {                      // nothing drawn here
    fragColor = vec4(uBackground, 1.0);
    return;
  }
  if (!uEnabled) {
    fragColor = vec4(c.rgb, 1.0);
    return;
  }
  float d = c.a;
  float obscurance = 0.0;
  for (int ring = 1; ring <= 2; ring++) {
    float r = uRadius * float(ring);
    for (int i = 0; i < 8; i++) {
      float a = (float(i) + 0.5 * float(ring - 1)) * 0.78539816;
      float n = textureLod(tScene, vUv + vec2(cos(a), sin(a)) * r * uTexel, 0.0).a;
      if (n > 0.0) obscurance += max(0.0, d - n) / float(ring);
    }
  }
  float shade = exp(-obscurance * 20.0 * uStrength);
  fragColor = vec4(c.rgb * shade, 1.0);
}
`;

export function createEdlPass() {
  const material = new THREE.ShaderMaterial({
    glslVersion: THREE.GLSL3,
    vertexShader: quadVertex,
    fragmentShader: edlFragment,
    uniforms: {
      tScene: { value: null },
      uTexel: { value: new THREE.Vector2(1, 1) },
      uStrength: { value: 1.0 },
      uRadius: { value: 1.4 },
      uEnabled: { value: true },
      uBackground: { value: new THREE.Color(0x0d1117) },
    },
    depthTest: false,
    depthWrite: false,
  });
  // one triangle covering the screen
  const geo = new THREE.BufferGeometry();
  geo.setAttribute('position', new THREE.Float32BufferAttribute([-1, -1, 0, 3, -1, 0, -1, 3, 0], 3));
  geo.setAttribute('uv', new THREE.Float32BufferAttribute([0, 0, 2, 0, 0, 2], 2));
  const mesh = new THREE.Mesh(geo, material);
  mesh.frustumCulled = false;
  const scene = new THREE.Scene();
  scene.add(mesh);
  const camera = new THREE.Camera();
  return { scene, camera, material };
}

// ---------------------------------------------------------------- classes

// palette for classification colour mode
export const CLASS_COLORS = {
  0: [0.55, 0.55, 0.55], 1: [0.78, 0.78, 0.78], 2: [0.62, 0.44, 0.26], 3: [0.60, 0.88, 0.40],
  4: [0.30, 0.72, 0.22], 5: [0.08, 0.50, 0.12], 6: [0.92, 0.30, 0.20], 7: [1.00, 0.10, 1.00],
  8: [0.95, 0.95, 0.30], 9: [0.20, 0.45, 0.98], 10: [0.55, 0.40, 0.55], 11: [0.40, 0.40, 0.45],
  12: [0.95, 0.75, 0.60], 13: [0.95, 0.95, 0.20], 14: [0.95, 0.95, 0.20], 15: [0.85, 0.85, 0.10],
  16: [0.95, 0.95, 0.20], 17: [0.98, 0.78, 0.15], 18: [1.00, 0.35, 0.80], 20: [0.45, 0.32, 0.20],
  21: [0.92, 0.98, 1.00], 22: [0.40, 0.90, 0.90],
};

// toggle groups shown in the panel
export const CLASS_GROUPS = [
  { name: 'Ground', classes: [2, 20], on: true },
  { name: 'Building', classes: [6], on: true },
  { name: 'Vegetation', classes: [3, 4, 5], on: true },
  { name: 'Water', classes: [9], on: true },
  { name: 'Bridge / deck', classes: [17], on: true },
  { name: 'Unclassified', classes: [0, 1], on: true },
  { name: 'Noise (low/high)', classes: [7, 18], on: false },
  { name: 'Other', classes: null, on: true },   // anything not listed above
];

export function updateClassTexture(material, groupState) {
  const tex = material.uniforms.uClassTex.value;
  const data = tex.image.data;
  const listed = new Set(CLASS_GROUPS.flatMap((g) => g.classes || []));
  for (let c = 0; c < 256; c++) {
    let col = CLASS_COLORS[c];
    if (!col) {   // deterministic colour for unknown codes
      const h = ((c * 2654435761) >>> 0) / 4294967296;
      col = new THREE.Color().setHSL(h, 0.6, 0.6).toArray();
    }
    let visible = true;
    for (let g = 0; g < CLASS_GROUPS.length; g++) {
      const grp = CLASS_GROUPS[g];
      const member = grp.classes ? grp.classes.includes(c) : !listed.has(c);
      if (member) visible = groupState[g];
    }
    data[c * 4] = Math.round(col[0] * 255);
    data[c * 4 + 1] = Math.round(col[1] * 255);
    data[c * 4 + 2] = Math.round(col[2] * 255);
    data[c * 4 + 3] = visible ? 255 : 0;
  }
  tex.needsUpdate = true;
}
