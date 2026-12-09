<script setup lang="ts">
import { onBeforeUnmount, onMounted, ref } from 'vue';
import { Starmap, type PanDirection } from './Starmap';
import type { ServerMessage } from './protocol';

const canvas = ref<HTMLCanvasElement | null>(null);
const status = ref('连接中…');
const received = ref(0);
const total = ref(0);
const chunks = ref(0);
const lastChunkMs = ref(0);
const elapsedMs = ref(0);
const fps = ref(0);
const activeDirs = ref<PanDirection[]>([]);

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

function centerMap(): void {
  heldKeys.clear();
  pointerDir = null;
  syncPan();
  map?.resetPan();
}

function onKeyDown(event: KeyboardEvent): void {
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

onMounted(() => {
  if (!canvas.value) {
    return;
  }

  map = new Starmap(canvas.value);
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
