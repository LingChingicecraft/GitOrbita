<script setup lang="ts">
import { onBeforeUnmount, onMounted, ref } from 'vue';
import { Starmap } from './Starmap';
import type { ServerMessage } from './protocol';

const canvas = ref<HTMLCanvasElement | null>(null);
const status = ref('连接中…');
const received = ref(0);
const total = ref(0);
const chunks = ref(0);
const lastChunkMs = ref(0);
const elapsedMs = ref(0);
const fps = ref(0);

let map: Starmap | undefined;
let socket: WebSocket | undefined;
let timer: number | undefined;
let startedAt = 0;
let finished = false;

function tokenFromPath(): string {
  return location.pathname.split('/').filter(Boolean)[0] ?? '';
}

function fail(message: string): void {
  status.value = '错误：' + message;
  window.__gitorbitaShowFatal?.(message);
}

onMounted(() => {
  if (!canvas.value) {
    return;
  }

  map = new Starmap(canvas.value);
  timer = window.setInterval(() => {
    fps.value = map?.fps ?? 0;
  }, 500);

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
</style>
