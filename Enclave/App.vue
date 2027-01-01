<script setup lang="ts">
import { onBeforeUnmount, onMounted, ref } from 'vue';
import { Starmap, type PanDirection } from './Starmap';
import { StarCards } from './StarCards';
import type { ServerMessage } from './protocol';
import presetsJson from './starmap-presets.json';

const starTheme = new URLSearchParams(location.search).get('theme') ?? 'dai-lan';
document.documentElement.dataset.theme = starTheme;

interface LayoutParameters {
  stepDegrees: number;
  radiusMin: number;
  radiusMax: number;
  radiusMode: string;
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
  glowRadius: number;
  trailLength: number;
  cardsEnabled: boolean;
  cardDistance: number;
  [key: string]: unknown;
}

const presets = (presetsJson as { presets: { name: string; layout: LayoutParameters; render?: RenderState }[] }).presets;

/** 与后端 SharedLimits.RenderMaxNodes 保持一致；星图渲染上限，独立于浏览/体检窗口。 */
const MAX_RENDER_NODES = 50000;
const fallbackLayout: LayoutParameters = {
  stepDegrees: 47,
  radiusMin: 0.08,
  radiusMax: 0.9,
  radiusMode: 'angle',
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
  glowRadius: 0,
  trailLength: 0,
  cardsEnabled: true,
  cardDistance: 1.0,
};

const canvas = ref<HTMLCanvasElement | null>(null);
const cardCanvas = ref<HTMLCanvasElement | null>(null);
const status = ref('连接中…');
const received = ref(0);
const total = ref(0);
const chunks = ref(0);
const lastChunkMs = ref(0);
const elapsedMs = ref(0);
const fps = ref(0);
const activeDirs = ref<PanDirection[]>([]);
const drawerOpen = ref(false);
const drawerButtonVisible = ref(true);
const saving = ref(false);
const layoutLoaded = ref(false);
const presetName = ref(presets[0]?.name ?? '默认');
const layout = ref<LayoutParameters>({ ...(presets[0]?.layout ?? fallbackLayout) });
const render = ref<RenderState>({ ...fallbackRender });
const selectedSha = ref<string | undefined>(undefined);
const starMapRepoId = ref<string>('');

let map: Starmap | undefined;
let cards: StarCards | undefined;
let socket: WebSocket | undefined;
let timer: number | undefined;
let drawerCloseTimer: number | undefined;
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

function openDrawer(): void {
  if (drawerCloseTimer !== undefined) {
    window.clearTimeout(drawerCloseTimer);
    drawerCloseTimer = undefined;
  }

  drawerButtonVisible.value = false;
  drawerOpen.value = true;
}

function closeDrawer(): void {
  if (!drawerOpen.value) {
    return;
  }

  drawerOpen.value = false;
  drawerButtonVisible.value = false;
  if (drawerCloseTimer !== undefined) {
    window.clearTimeout(drawerCloseTimer);
  }

  drawerCloseTimer = window.setTimeout(() => {
    drawerButtonVisible.value = true;
    drawerCloseTimer = undefined;
  }, 280);
}
function centerMap(): void {
  heldKeys.clear();
  pointerDir = null;
  syncPan();
  map?.resetPan();
}

function onKeyDown(event: KeyboardEvent): void {
  if (event.key === 'Escape' && drawerOpen.value) {
    closeDrawer();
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
      radiusMode: String(layoutData.radiusMode ?? layout.value.radiusMode),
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
      glowRadius: Number(renderData.glowRadius ?? render.value.glowRadius),
      trailLength: Number(renderData.trailLength ?? render.value.trailLength),
      cardsEnabled: Boolean(renderData.cardsEnabled ?? render.value.cardsEnabled),
      cardDistance: Number(renderData.cardDistance ?? render.value.cardDistance),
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
  const maxNodes = Number(layout.value.maxNodes);
  layout.value.maxNodes = Number.isFinite(maxNodes) ? Math.min(MAX_RENDER_NODES, Math.max(1, Math.round(maxNodes))) : 3000;
  const radiusMode = String(layout.value.radiusMode || 'angle').toLowerCase();
  layout.value.radiusMode = ['angle', 'index', 'archimedean', 'fermat'].includes(radiusMode)
    ? radiusMode
    : 'angle';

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
  const glowRadius = Number(render.value.glowRadius);
  render.value.glowRadius = Number.isFinite(glowRadius)
    ? Math.min(64, Math.max(0, glowRadius))
    : 0;
  const trailLength = Number(render.value.trailLength);
  render.value.trailLength = Number.isFinite(trailLength)
    ? Math.min(10, Math.max(0, trailLength))
    : 0;
  render.value.cardsEnabled = Boolean(render.value.cardsEnabled);
  const cardDistance = Number(render.value.cardDistance);
  render.value.cardDistance = Number.isFinite(cardDistance)
    ? Math.min(1000, Math.max(0.05, cardDistance))
    : 1.0;

  saving.value = true;
  try {
    const response = await fetch(`/${tokenFromPath()}/layout`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ layout: layout.value, render: render.value }),
    });
    if (!response.ok) {
      throw new Error(`保存失败：${response.status}`);
    }

    // Radius profiles change node positions on the C# side. Ask the bridge
    // to rebuild and resend the graph, while keeping the drawer open.
    status.value = '重新加载星图…';
    socket?.send(JSON.stringify({ type: 'reload', v: 1 }));
    // Keep the drawer open; 关闭 is the only action that closes it.
  } finally {
    saving.value = false;
  }
}

/**
 * 从当前主题的 CSS 变量读取卡片配色。
 *
 * 左上角 HUD 和抽屉都用同一组 --star-* 变量；卡片跟随它们，
 * 这样四个主题下卡片不会始终是黛蓝的深蓝底。
 */
function syncCardTheme(): void {
  if (!cards) {
    return;
  }

  const style = getComputedStyle(document.documentElement);
  const value = (name: string, fallback: string): string =>
    style.getPropertyValue(name).trim() || fallback;

  cards.setTheme({
    panelBg: value('--star-panel-bg', 'rgba(12, 24, 42, 0.90)'),
    panelBorder: value('--star-panel-border', 'rgba(90, 140, 200, 0.55)'),
    title: value('--star-title', '#CFE3FF'),
    text: value('--star-panel-text', '#9FB8D8'),
    subtle: value('--star-accent', '#6F8FB5'),
    accent: value('--star-accent', '#8FD0FF'),
  });
}

onMounted(() => {
  if (!canvas.value) {
    return;
  }

  map = new Starmap(canvas.value);
  if (cardCanvas.value) {
    cards = new StarCards(cardCanvas.value);
    syncCardTheme();
    map.cardHitTest = (x, y) => cards?.hitTest(x, y) ?? null;
    map.onNodeClick = (node) => {
      selectedSha.value = node.sha;
    };
    map.onNodeDoubleClick = (node) => {
      selectedSha.value = node.sha;
      socket?.send(JSON.stringify({
        type: 'navigate',
        v: 1,
        repoId: starMapRepoId.value,
        sha: node.sha,
      }));
    };
    map.onFrame = () => {
      map?.updateCards(cards!, {
        enabled: Boolean(render.value.cardsEnabled),
        distance: Number(render.value.cardDistance),
        selectedSha: selectedSha.value,
      });
    };
  }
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
      starMapRepoId.value = message.repoId;
      total.value = message.totalNodes;
      received.value = 0;
      chunks.value = 0;
      finished = false;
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
  if (drawerCloseTimer !== undefined) {
    window.clearTimeout(drawerCloseTimer);
  }
  window.removeEventListener('keydown', onKeyDown);
  window.removeEventListener('keyup', onKeyUp);
  window.removeEventListener('pointerup', onWindowPointerUp);
  window.removeEventListener('blur', onWindowBlur);
  map?.setPanVector(0, 0);
  map && (map.onFrame = undefined);
  socket?.close();
});
</script>

<template>
  <canvas ref="canvas" class="star-canvas"></canvas>
  <canvas ref="cardCanvas" class="star-card-canvas" aria-hidden="true"></canvas>

  <button v-show="drawerButtonVisible" type="button" class="layout-toggle" :disabled="!layoutLoaded" @click="openDrawer">
    星图排布
  </button>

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
      <div class="drawer-head-actions">
        <button type="button" class="save-btn" :disabled="saving || !layoutLoaded" @click="saveLayout">
          {{ saving ? '保存中…' : '保存当前参数' }}
        </button>
        <button type="button" class="drawer-close" @click="closeDrawer">关闭</button>
      </div>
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
        <span>卷绕方式</span>
        <select v-model="layout.radiusMode">
          <option value="angle">等角螺线</option>
          <option value="archimedean">等速螺线</option>
          <option value="fermat">费马螺线</option>
          <option value="index">指数（旧）</option>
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

      <div class="section-title">渲染</div>
      <label class="field">
        <span>辉光半径</span>
        <input v-model.number="render.glowRadius" type="number" step="0.1" min="0" max="64" />
      </label>
      <label class="field">
        <span>拖尾长度</span>
        <input v-model.number="render.trailLength" type="number" step="0.1" min="0" max="10" />
      </label>
      <label class="field">
        <span>显示卡片</span>
        <input v-model="render.cardsEnabled" type="checkbox" />
      </label>
      <label class="field">
        <span>近景距离</span>
        <input v-model.number="render.cardDistance" type="number" step="0.05" min="0.05" max="1000" />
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
:root {
  --star-panel-bg: rgba(8, 14, 26, 0.72);
  --star-panel-border: rgba(120, 180, 255, 0.25);
  --star-panel-text: #9fc4f0;
  --star-title: #cfe3ff;
  --star-accent: #8fd0ff;
  --star-status: #f0c674;
  --star-success: #7ee787;
  --star-error: #ff9b9b;
  --star-drawer-bg: rgba(8, 14, 26, 0.94);
  --star-drawer-border: #2a5d8f;
  --star-input-bg: #0a1020;
  --star-input-border: #1b2a44;
  --star-button-bg: #11305a;
  --star-button-text: #cfe3ff;
  --star-button-hover: #8fd0ff;
  --star-active-bg: #1e5a96;
  --star-active-shadow: rgba(143, 208, 255, 0.55);
  --star-scrollbar-track: #0a1020;
  --star-scrollbar-thumb: #1b4e86;
  --star-scrollbar-thumb-hover: #2a5d8f;
}

:root[data-theme="shuang-bai"] {
  --star-panel-bg: rgba(42, 49, 57, 0.78);
  --star-panel-border: rgba(158, 173, 187, 0.42);
  --star-panel-text: #c8d2dc;
  --star-title: #f0f4f8;
  --star-accent: #a9b8c6;
  --star-status: #d6b46a;
  --star-success: #8fdfa4;
  --star-error: #ff9b9b;
  --star-drawer-bg: rgba(29, 35, 42, 0.94);
  --star-drawer-border: #6e7c8c;
  --star-input-bg: rgba(13, 17, 22, 0.86);
  --star-input-border: #4a5563;
  --star-button-bg: rgba(58, 68, 79, 0.9);
  --star-button-text: #e8eef4;
  --star-button-hover: #a9b8c6;
  --star-active-bg: #4a5664;
  --star-active-shadow: rgba(169, 184, 198, 0.32);
  --star-scrollbar-track: #1d232a;
  --star-scrollbar-thumb: #8a98a6;
  --star-scrollbar-thumb-hover: #a9b8c6;
}

:root[data-theme="tao-yao"] {
  --star-panel-bg: rgba(39, 26, 54, 0.92);
  --star-panel-border: #7b5aa6;
  --star-panel-text: #d8c6f0;
  --star-title: #f2e9ff;
  --star-accent: #c9a7ff;
  --star-status: #e8c170;
  --star-success: #9be5b0;
  --star-error: #ff9b9b;
  --star-drawer-bg: rgba(33, 22, 46, 0.96);
  --star-drawer-border: #7b5aa6;
  --star-input-bg: #1a1028;
  --star-input-border: #4a356a;
  --star-button-bg: #4a2f66;
  --star-button-text: #f2e9ff;
  --star-button-hover: #c9a7ff;
  --star-active-bg: #6b4590;
  --star-active-shadow: rgba(201, 167, 255, 0.4);
  --star-scrollbar-track: #21162e;
  --star-scrollbar-thumb: #7b5aa6;
  --star-scrollbar-thumb-hover: #9b78c4;
}

:root[data-theme="ai-lv"] {
  --star-panel-bg: rgba(9, 32, 21, 0.9);
  --star-panel-border: #3e7a57;
  --star-panel-text: #bfe3cc;
  --star-title: #e3f5e9;
  --star-accent: #8fddb0;
  --star-status: #e8c170;
  --star-success: #9be5b0;
  --star-error: #ff9b9b;
  --star-drawer-bg: rgba(8, 27, 18, 0.96);
  --star-drawer-border: #3e7a57;
  --star-input-bg: #0b2116;
  --star-input-border: #2f5c43;
  --star-button-bg: #1c4a33;
  --star-button-text: #e3f5e9;
  --star-button-hover: #8fddb0;
  --star-active-bg: #2e6b4b;
  --star-active-shadow: rgba(143, 221, 176, 0.4);
  --star-scrollbar-track: #081b12;
  --star-scrollbar-thumb: #3e7a57;
  --star-scrollbar-thumb-hover: #5a9b74;
}

.star-card-canvas {
  position: absolute;
  inset: 0;
  width: 100%;
  height: 100%;
  display: block;
  pointer-events: none;
  z-index: 2;
}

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
  border: 1px solid var(--star-drawer-border);
  border-radius: 8px;
  background: var(--star-button-bg);
  color: var(--star-button-text);
  font: 13px/1 'Segoe UI', 'Microsoft YaHei', sans-serif;
  cursor: pointer;
  z-index: 6;
}

.layout-toggle:hover {
  border-color: var(--star-button-hover);
}

.hud {
  position: absolute;
  left: 16px;
  top: 16px;
  padding: 12px 14px;
  border: 1px solid var(--star-panel-border);
  background: var(--star-panel-bg);
  border-radius: 8px;
  font: 12px/1.7 Consolas, 'Cascadia Mono', monospace;
  color: var(--star-panel-text);
  pointer-events: none;
  min-width: 210px;
}

.hud-title {
  color: var(--star-title);
  margin-bottom: 6px;
  letter-spacing: 0.04em;
}

.hud-status {
  color: var(--star-status);
  margin-bottom: 6px;
}

.hud-status.done {
  color: var(--star-success);
}

.hud-status.error {
  color: var(--star-error);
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
  border-left: 1px solid var(--star-drawer-border);
  background: var(--star-drawer-bg);
  color: var(--star-title);
  transform: translateX(105%);
  transition: transform 0.28s cubic-bezier(0.2, 0.8, 0.2, 1);
  will-change: transform;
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
  border-bottom: 1px solid var(--star-drawer-border);
  font: 14px/1 'Segoe UI', 'Microsoft YaHei', sans-serif;
  letter-spacing: 0.04em;
}

.drawer-head-actions {
  display: flex;
  align-items: center;
  gap: 8px;
}

.drawer-close {
  padding: 7px 14px;
  border: 1px solid var(--star-drawer-border);
  border-radius: 8px;
  background: transparent;
  color: var(--star-button-text);
  font: 13px/1 'Segoe UI', 'Microsoft YaHei', sans-serif;
  cursor: pointer;
}

.drawer-close:hover {
  border-color: var(--star-button-hover);
}

.section-title {
  margin-top: 6px;
  padding-top: 10px;
  border-top: 1px solid var(--star-drawer-border);
  color: var(--star-accent);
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
  scrollbar-width: thin;
  scrollbar-color: var(--star-scrollbar-thumb) var(--star-scrollbar-track);
}

.drawer-body::-webkit-scrollbar {
  width: 10px;
}

.drawer-body::-webkit-scrollbar-track {
  background: var(--star-scrollbar-track);
}

.drawer-body::-webkit-scrollbar-thumb {
  background: var(--star-scrollbar-thumb);
  border: 2px solid var(--star-scrollbar-track);
  border-radius: 5px;
}

.drawer-body::-webkit-scrollbar-thumb:hover {
  background: var(--star-scrollbar-thumb-hover);
}

.field {
  display: grid;
  grid-template-columns: 84px 1fr;
  align-items: center;
  gap: 10px;
  font: 12px/1.4 'Segoe UI', 'Microsoft YaHei', sans-serif;
  color: var(--star-panel-text);
}

.field input,
.field select {
  width: 100%;
  box-sizing: border-box;
  padding: 5px 8px;
  border: 1px solid var(--star-input-border);
  border-radius: 6px;
  background: var(--star-input-bg);
  color: var(--star-title);
  font: 12px/1.4 Consolas, 'Cascadia Mono', monospace;
}

.field input:focus,
.field select:focus {
  outline: none;
  border-color: var(--star-accent);
}

.save-btn {
  padding: 7px 18px;
  border: 1px solid var(--star-drawer-border);
  border-radius: 8px;
  background: var(--star-button-bg);
  color: var(--star-button-text);
  font: 13px/1 'Segoe UI', 'Microsoft YaHei', sans-serif;
  cursor: pointer;
}

.save-btn:hover {
  border-color: var(--star-button-hover);
}

.save-btn:disabled {
  opacity: 0.6;
  cursor: default;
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
  border: 1px solid var(--star-drawer-border);
  border-radius: 8px;
  background: var(--star-button-bg);
  color: var(--star-button-text);
  font: 18px/1 Consolas, 'Cascadia Mono', monospace;
  cursor: pointer;
  outline: none;
}

.dpad-btn:hover {
  border-color: var(--star-button-hover);
}

.dpad-btn.active {
  background: var(--star-active-bg);
  border-color: var(--star-button-hover);
  color: var(--star-title);
  box-shadow: 0 0 12px var(--star-active-shadow);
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
  color: var(--star-accent);
}

.dpad-btn.right {
  grid-area: 2 / 3;
}

.dpad-btn.down {
  grid-area: 3 / 2;
}
</style>
