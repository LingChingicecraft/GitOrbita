<script setup lang="ts">
import { onBeforeUnmount, onMounted, ref } from 'vue';
import { Starmap, type PanDirection } from './Starmap';
import type { ServerMessage } from './protocol';
import presetsJson from './starmap-presets.json';

interface LayoutParameters {
  stepDegrees: number;
  radiusMin: number;
  radiusMax: number;
  horizontalScale: number;
  verticalScale: number;
  thickness: number;
  maxNodes: number;
}

interface RenderState {
  cameraZ: number;
  zoomMin: number;
  zoomMax: number;
  coordinateScale: number;
  [key: string]: unknown;
}

const presets = (presetsJson as { presets: { name: string; layout: LayoutParameters; render?: RenderState }[] }).presets;
const fallbackLayout: LayoutParameters = {
  stepDegrees: 47,
  radiusMin: 0.08,
  radiusMax: 0.9,
  horizontalScale: 0.45,
  verticalScale: 0.35,
  thickness: 0,
  maxNodes: 3000,
};
const fallbackRender: RenderState = {
  cameraZ: 2.8,
  zoomMin: 0.15,
  zoomMax: 12,
  coordinateScale: 2.2,
};

const canvas = ref<HTMLCanvasElement | null>(null);
const status = ref('连接中…');
const received = ref(0);
const total = ref(0);
const chunks = ref(0);
const lastChunkMs = ref(0);
const elapsedMs = ref(0);
const fps = ref(0);
const activeDirs = ref<PanDirection[]>([]);
const glowEnabled = ref(false);
const trailEnabled = ref(false);
const drawerOpen = ref(false);
const saving = ref(false);
const layoutLoaded = ref(false);
const presetName = ref(presets[0]?.name ?? '默认');
const layout = ref<LayoutParameters>({ ...(presets[0]?.layout ?? fallbackLayout) });
const render = ref<RenderState>({ ...fallbackRender });

let map: Starmap | undefined;
let socket: WebSocket | undefined;
let timer: number | undefined;
let startedAt = 0;
let finished = false;

const heldKeys = new Set<PanDirection>();
let pointerDir: PanDirection | null = null;

function tokenFromPath(): string {
  return location.pathname.split('/').filter(Boolean)[0] ?? '';
}

function fail(message: string): void {
  status.value = '错误：' + message;
  window.__gitorbitaShowFatal?.(message);
}

function directionFromKey(key: string): PanDirection | null {
  switch (key) {
    case 'ArrowUp':
      return 'up';
    case 'ArrowDown':
      return 'down';
    case 'ArrowLeft':
      return 'left';
    case 'ArrowRight':
      return 'right';
    default:
      return null;
  }
}

function vectorFor(dirs: readonly PanDirection[]): { x: number; y: number } {
  let x = 0;
  let y = 0;
  if (dirs.includes('up')) {
    y += 1;
  }
  if (dirs.includes('down')) {
    y -= 1;
  }
  if (dirs.includes('left')) {
    x -= 1;
  }
  if (dirs.includes('right')) {
    x += 1;
  }
  return { x, y };
}

function syncPan(): void {
  const dirs = new Set<PanDirection>(heldKeys);
  if (pointerDir) {
    dirs.add(pointerDir);
  }

  activeDirs.value = [...dirs];
  const vector = vectorFor(activeDirs.value);
  map?.setPanVector(vector.x, vector.y);
}

function startPointerPan(direction: PanDirection): void {
  pointerDir = direction;
  syncPan();
  const vector = vectorFor(activeDirs.value);
  map?.nudgeVector(vector.x, vector.y);
}

function stopPointerPan(direction?: PanDirection): void {
  if (direction && pointerDir !== direction) {
    return;
  }

  pointerDir = null;
  syncPan();
}

function toggleGlow(): void {
  glowEnabled.value = !glowEnabled.value;
  map?.setGlowEnabled(glowEnabled.value);
}

function toggleTrail(): void {
  trailEnabled.value = !trailEnabled.value;
  map?.setTrailEnabled(trailEnabled.value);
}

function centerMap(): void {
  heldKeys.clear();
  pointerDir = null;
  syncPan();
  map?.resetPan();
}

function onKeyDown(event: KeyboardEvent): void {
  if (event.key === 'Escape' && drawerOpen.value) {
    drawerOpen.value = false;
    return;
  }

  const direction = directionFromKey(event.key);
  if (!direction) {
    return;
  }

  event.preventDefault();
  if (heldKeys.has(direction)) {
    return;
  }

  heldKeys.add(direction);
  syncPan();
}

function onKeyUp(event: KeyboardEvent): void {
  const direction = directionFromKey(event.key);
  if (!direction) {
    return;
  }

  heldKeys.delete(direction);
  syncPan();
}

function onWindowPointerUp(): void {
  if (pointerDir) {
    pointerDir = null;
    syncPan();
  }
}

function onWindowBlur(): void {
  heldKeys.clear();
  pointerDir = null;
  syncPan();
}

function applyPreset(name: string): void {
  const preset = presets.find((item) => item.name === name);
  if (preset) {
    layout.value = { ...preset.layout };
    if (preset.render) {
      render.value = { ...render.value, ...preset.render };
    }
  }
}

async function loadLayout(): Promise<void> {
  try {
    const response = await fetch(`/${tokenFromPath()}/layout`);
    if (!response.ok) {
      layoutLoaded.value = true;
      return;
    }

    const data = (await response.json()) as Record<string, unknown>;
    const layoutData = (data.layout ?? data) as Record<string, unknown>;
    layout.value = {
      stepDegrees: Number(layoutData.stepDegrees ?? layout.value.stepDegrees),
      radiusMin: Number(layoutData.radiusMin ?? layout.value.radiusMin),
      radiusMax: Number(layoutData.radiusMax ?? layout.value.radiusMax),
      horizontalScale: Number(layoutData.horizontalScale ?? layout.value.horizontalScale),
      verticalScale: Number(layoutData.verticalScale ?? layout.value.verticalScale),
      thickness: Number(layoutData.thickness ?? layout.value.thickness),
      maxNodes: Number(layoutData.maxNodes ?? layout.value.maxNodes),
    };

    const renderData = (data.render ?? {}) as Record<string, unknown>;
    render.value = {
      ...render.value,
      ...renderData,
      cameraZ: Number(renderData.cameraZ ?? render.value.cameraZ),
      zoomMin: Number(renderData.zoomMin ?? render.value.zoomMin),
      zoomMax: Number(renderData.zoomMax ?? render.value.zoomMax),
      coordinateScale: Number(renderData.coordinateScale ?? render.value.coordinateScale),
    };

    const match = presets.find((preset) =>
      Object.entries(preset.layout).every(
        ([key, value]) => Number(layout.value[key as keyof LayoutParameters]) === Number(value),
      ),
    );
    presetName.value = match?.name ?? '自定义';
  } catch {
    // 读取失败时保留预设值。
  } finally {
    layoutLoaded.value = true;
  }
}

async function saveLayout(): Promise<void> {
  const step = Number(layout.value.stepDegrees);
  layout.value.stepDegrees = Number.isFinite(step) ? Math.min(3600, Math.max(0, step)) : 0;

  const cameraZ = Number(render.value.cameraZ);
  render.value.cameraZ = Number.isFinite(cameraZ) ? Math.min(1_000_000, Math.max(0.01, cameraZ)) : 2.8;
  const zoomMin = Number(render.value.zoomMin);
  render.value.zoomMin = Number.isFinite(zoomMin) ? Math.min(1_000_000, Math.max(0.0001, zoomMin)) : 0.15;
  const zoomMax = Number(render.value.zoomMax);
  render.value.zoomMax = Number.isFinite(zoomMax)
    ? Math.min(1_000_000, Math.max(0.0002, zoomMax))
    : 12;
  const coordinateScale = Number(render.value.coordinateScale);
  render.value.coordinateScale = Number.isFinite(coordinateScale)
    ? Math.min(1_000_000, Math.max(0, coordinateScale))
    : 2.2;

  saving.value = true;
  try {
    await fetch(`/${tokenFromPath()}/layout`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ layout: layout.value, render: render.value }),
    });
    location.reload();
  } finally {
    saving.value = false;
  }
}

onMounted(() => {
  if (!canvas.value) {
    return;
  }

  map = new Starmap(canvas.value);
  void loadLayout();
  timer = window.setInterval(() => {
    fps.value = map?.fps ?? 0;
  }, 500);

  window.addEventListener('keydown', onKeyDown);
  window.addEventListener('keyup', onKeyUp);
  window.addEventListener('pointerup', onWindowPointerUp);
  window.addEventListener('blur', onWindowBlur);

  const token = tokenFromPath();
  const scheme = location.protocol === 'https:' ? 'wss' : 'ws';
  const url = `${scheme}://${location.host}/${token}/ws`;

  socket = new WebSocket(url);

  socket.onopen = () => {
    status.value = '握手…';
    socket?.send(JSON.stringify({ type: 'hello', v: 1 }));
  };

  socket.onerror = () => fail('WebSocket 连接失败');

  socket.onclose = () => {
    if (!finished) {
      status.value = '连接已关闭';
    }
  };

  socket.onmessage = (event) => {
    const started = performance.now();
    let message: ServerMessage;
    try {
      message = JSON.parse(String(event.data)) as ServerMessage;
    } catch (error) {
      fail('消息解析失败：' + String(error));
      return;
    }

    if (message.type === 'schema') {
      status.value = '已握手';
      return;
    }

    if (message.type === 'params') {
      map?.applyParams(message);
      return;
    }

    if (message.type === 'snapshot') {
      total.value = message.totalNodes;
      received.value = 0;
      chunks.value = 0;
      map?.preallocate(message.totalNodes, message.totalEdges);
      startedAt = performance.now();
      status.value = '接收中…';
      return;
    }

    if (message.type === 'chunk') {
      map?.addChunk(message.nodes, message.edges);
      received.value += message.nodes.length;
      chunks.value += 1;
      lastChunkMs.value = performance.now() - started;

      if (message.last) {
        finished = true;
        elapsedMs.value = Math.round(performance.now() - startedAt);
        status.value = '完成';
      }
    }
  };
});

onBeforeUnmount(() => {
  if (timer !== undefined) {
    window.clearInterval(timer);
  }
  window.removeEventListener('keydown', onKeyDown);
  window.removeEventListener('keyup', onKeyUp);
  window.removeEventListener('pointerup', onWindowPointerUp);
  window.removeEventListener('blur', onWindowBlur);
  map?.setPanVector(0, 0);
  socket?.close();
});
</script>

<template>
  <canvas ref="canvas" class="star-canvas"></canvas>

  <button v-show="!drawerOpen" type="button" class="layout-toggle" :disabled="!layoutLoaded" @click="drawerOpen = true">
    星图排布
  </button>

  <div class="effects">
    <button
      type="button"
      class="effects-toggle"
      :class="{ active: glowEnabled }"
      @click="toggleGlow"
    >辉光</button>
    <button
      type="button"
      class="effects-toggle"
      :class="{ active: trailEnabled }"
      @click="toggleTrail"
    >拖尾</button>
  </div>

  <div class="hud">
    <div class="hud-title">GitOrbita · bridge spike</div>
    <div class="hud-status" :class="{ done: status === '完成', error: status.startsWith('错误') }">
      {{ status }}
    </div>
    <div class="hud-row"><span>nodes</span><span>{{ received }} / {{ total }}</span></div>
    <div class="hud-row"><span>chunks</span><span>{{ chunks }}</span></div>
    <div class="hud-row"><span>last chunk</span><span>{{ lastChunkMs.toFixed(1) }} ms</span></div>
    <div class="hud-row"><span>elapsed</span><span>{{ elapsedMs }} ms</span></div>
    <div class="hud-row"><span>fps</span><span>{{ fps }}</span></div>
  </div>

  <aside class="drawer" :class="{ open: drawerOpen }" aria-label="星图排布">
    <header class="drawer-head">
      <span>星图排布</span>
      <button type="button" class="save-btn" :disabled="saving || !layoutLoaded" @click="saveLayout">
        {{ saving ? '保存中…' : '保存' }}
      </button>
    </header>

    <div class="drawer-body">
      <label class="field">
        <span>默认排布</span>
        <select v-model="presetName" @change="applyPreset(presetName)">
          <option value="自定义">自定义</option>
          <option v-for="preset in presets" :key="preset.name" :value="preset.name">
            {{ preset.name }}
          </option>
        </select>
      </label>
      <label class="field">
        <span>步长角</span>
        <input v-model.number="layout.stepDegrees" type="number" step="1" min="0" max="3600" />
      </label>
      <label class="field">
        <span>最小半径</span>
        <input v-model.number="layout.radiusMin" type="number" step="0.01" min="0" max="1000000" />
      </label>
      <label class="field">
        <span>最大半径</span>
        <input v-model.number="layout.radiusMax" type="number" step="0.01" min="0" max="1000000" />
      </label>
      <label class="field">
        <span>横向缩放</span>
        <input v-model.number="layout.horizontalScale" type="number" step="0.01" min="0" max="1000000" />
      </label>
      <label class="field">
        <span>纵向缩放</span>
        <input v-model.number="layout.verticalScale" type="number" step="0.01" min="0" max="1000000" />
      </label>
      <label class="field">
        <span>厚度</span>
        <input v-model.number="layout.thickness" type="number" step="0.01" min="0" max="1000000" />
      </label>
      <label class="field">
        <span>节点上限</span>
        <input v-model.number="layout.maxNodes" type="number" step="100" min="1" max="200000" />
      </label>

      <div class="section-title">视角 / 深度</div>
      <label class="field">
        <span>相机距离</span>
        <input v-model.number="render.cameraZ" type="number" step="0.1" min="0.01" max="1000000" />
      </label>
      <label class="field">
        <span>最近距离</span>
        <input v-model.number="render.zoomMin" type="number" step="0.01" min="0.0001" max="1000000" />
      </label>
      <label class="field">
        <span>最远距离</span>
        <input v-model.number="render.zoomMax" type="number" step="0.5" min="0.0002" max="1000000" />
      </label>
      <label class="field">
        <span>坐标缩放</span>
        <input v-model.number="render.coordinateScale" type="number" step="0.1" min="0" max="1000000" />
      </label>
    </div>
  </aside>

  <div class="dpad" aria-label="移动星图">
    <button
      type="button"
      class="dpad-btn up"
      :class="{ active: activeDirs.includes('up') }"
      @pointerdown.prevent="startPointerPan('up')"
      @pointerup="stopPointerPan('up')"
      @pointerleave="stopPointerPan('up')"
      @pointercancel="stopPointerPan('up')"
    >↑</button>
    <button
      type="button"
      class="dpad-btn center"
      title="回到中心"
      @click="centerMap"
    >◎</button>
    <button
      type="button"
      class="dpad-btn left"
      :class="{ active: activeDirs.includes('left') }"
      @pointerdown.prevent="startPointerPan('left')"
      @pointerup="stopPointerPan('left')"
      @pointerleave="stopPointerPan('left')"
      @pointercancel="stopPointerPan('left')"
    >←</button>
    <button
      type="button"
      class="dpad-btn right"
      :class="{ active: activeDirs.includes('right') }"
      @pointerdown.prevent="startPointerPan('right')"
      @pointerup="stopPointerPan('right')"
      @pointerleave="stopPointerPan('right')"
      @pointercancel="stopPointerPan('right')"
    >→</button>
    <button
      type="button"
      class="dpad-btn down"
      :class="{ active: activeDirs.includes('down') }"
      @pointerdown.prevent="startPointerPan('down')"
      @pointerup="stopPointerPan('down')"
      @pointerleave="stopPointerPan('down')"
      @pointercancel="stopPointerPan('down')"
    >↓</button>
  </div>
</template>

<style>
.star-canvas {
  position: absolute;
  inset: 0;
  width: 100%;
  height: 100%;
  display: block;
}

.layout-toggle {
  position: absolute;
  top: 16px;
  right: 20px;
  padding: 7px 14px;
  border: 1px solid #2a5d8f;
  border-radius: 8px;
  background: rgba(17, 48, 90, 0.82);
  color: #cfe3ff;
  font: 13px/1 'Segoe UI', 'Microsoft YaHei', sans-serif;
  cursor: pointer;
  z-index: 6;
}

.layout-toggle:hover {
  border-color: #8fd0ff;
}

.hud {
  position: absolute;
  left: 16px;
  top: 16px;
  padding: 12px 14px;
  border: 1px solid rgba(120, 180, 255, 0.25);
  background: rgba(8, 14, 26, 0.72);
  border-radius: 8px;
  font: 12px/1.7 Consolas, 'Cascadia Mono', monospace;
  color: #9fc4f0;
  pointer-events: none;
  min-width: 210px;
}

.hud-title {
  color: #cfe3ff;
  margin-bottom: 6px;
  letter-spacing: 0.04em;
}

.hud-status {
  color: #f0c674;
  margin-bottom: 6px;
}

.hud-status.done {
  color: #7ee787;
}

.hud-status.error {
  color: #ff9b9b;
}

.hud-row {
  display: flex;
  justify-content: space-between;
  gap: 18px;
}

.drawer {
  position: absolute;
  top: 0;
  right: 0;
  bottom: 200px;
  width: 340px;
  display: flex;
  flex-direction: column;
  border-left: 1px solid #2a5d8f;
  background: rgba(8, 14, 26, 0.94);
  color: #cfe3ff;
  transform: translateX(105%);
  transition: transform 0.22s ease;
  z-index: 5;
}

.drawer.open {
  transform: translateX(0);
}

.drawer-head {
  display: flex;
  align-items: center;
  justify-content: space-between;
  padding: 14px 16px;
  border-bottom: 1px solid rgba(42, 93, 143, 0.6);
  font: 14px/1 'Segoe UI', 'Microsoft YaHei', sans-serif;
  letter-spacing: 0.04em;
}

.section-title {
  margin-top: 6px;
  padding-top: 10px;
  border-top: 1px solid rgba(42, 93, 143, 0.45);
  color: #8fd0ff;
  font: 12px/1.4 'Segoe UI', 'Microsoft YaHei', sans-serif;
  letter-spacing: 0.04em;
}

.drawer-body {
  flex: 1;
  overflow-y: auto;
  padding: 14px 16px;
  display: flex;
  flex-direction: column;
  gap: 10px;
}

.field {
  display: grid;
  grid-template-columns: 84px 1fr;
  align-items: center;
  gap: 10px;
  font: 12px/1.4 'Segoe UI', 'Microsoft YaHei', sans-serif;
  color: #8aa4c8;
}

.field input,
.field select {
  width: 100%;
  box-sizing: border-box;
  padding: 5px 8px;
  border: 1px solid #1b2a44;
  border-radius: 6px;
  background: #0a1020;
  color: #cfe3ff;
  font: 12px/1.4 Consolas, 'Cascadia Mono', monospace;
}

.field input:focus,
.field select:focus {
  outline: none;
  border-color: #2a5d8f;
}

.save-btn {
  padding: 7px 18px;
  border: 1px solid #2a5d8f;
  border-radius: 8px;
  background: #11305a;
  color: #cfe3ff;
  font: 13px/1 'Segoe UI', 'Microsoft YaHei', sans-serif;
  cursor: pointer;
}

.save-btn:hover {
  border-color: #8fd0ff;
}

.save-btn:disabled {
  opacity: 0.6;
  cursor: default;
}

.effects {
  position: absolute;
  left: 20px;
  bottom: 20px;
  display: flex;
  gap: 8px;
  z-index: 4;
}

.effects-toggle {
  padding: 7px 14px;
  border: 1px solid #2a5d8f;
  border-radius: 8px;
  background: rgba(17, 48, 90, 0.82);
  color: #8aa4c8;
  font: 12px/1 'Segoe UI', 'Microsoft YaHei', sans-serif;
  cursor: pointer;
}

.effects-toggle.active {
  border-color: #8fd0ff;
  color: #ffffff;
  box-shadow: 0 0 12px rgba(143, 208, 255, 0.45);
}

.dpad {
  position: absolute;
  right: 20px;
  bottom: 20px;
  display: grid;
  grid-template-columns: 44px 44px 44px;
  grid-template-rows: 44px 44px 44px;
  gap: 6px;
  user-select: none;
  touch-action: none;
  z-index: 4;
}

.dpad-btn {
  display: flex;
  align-items: center;
  justify-content: center;
  margin: 0;
  padding: 0;
  border: 1px solid #2a5d8f;
  border-radius: 8px;
  background: rgba(17, 48, 90, 0.82);
  color: #cfe3ff;
  font: 18px/1 Consolas, 'Cascadia Mono', monospace;
  cursor: pointer;
  outline: none;
}

.dpad-btn:hover {
  border-color: #8fd0ff;
}

.dpad-btn.active {
  background: #1e5a96;
  border-color: #8fd0ff;
  color: #ffffff;
  box-shadow: 0 0 12px rgba(143, 208, 255, 0.55);
}

.dpad-btn.up {
  grid-area: 1 / 2;
}

.dpad-btn.left {
  grid-area: 2 / 1;
}

.dpad-btn.center {
  grid-area: 2 / 2;
  font-size: 15px;
  color: #8fd0ff;
}

.dpad-btn.right {
  grid-area: 2 / 3;
}

.dpad-btn.down {
  grid-area: 3 / 2;
}
</style>
