/**
 * 星图卡片覆盖层。
 *
 * 这里只做两件事：
 * 1. 把相机附近的 3D 星点投影成屏幕锚点，并按距离筛出少量候选；
 * 2. 在独立的 Canvas 2D 覆盖层上画固定大小的矩形卡片。
 *
 * 卡片不是 3D 物体，不旋转、不缩放、不做透视，也不创建 DOM 节点。
 * 这样 50k 星图不会变成 50k 个 Vue 组件。
 */

import * as THREE from 'three';
import type { StarNode } from './protocol';

/** 卡片显示/隐藏共用的距离参数。 */
export interface CardOptions {
  /** 是否显示卡片；关闭时连候选都不计算。 */
  enabled: boolean;
  /** 相机空间距离上限。 */
  distance: number;
  /** 当前选中的提交 SHA；选中卡片优先显示并高亮。 */
  selectedSha?: string;
}

/** 一张已通过距离筛选的卡片。 */
export interface CardCandidate {
  /** 节点在数组中的下标，用于拾取。 */
  index: number;
  /** 卡片锚点（节点投影后的屏幕坐标）。 */
  x: number;
  y: number;
  /** 节点到相机的世界距离。 */
  distance: number;
  /** 卡片矩形（固定屏幕像素，不随相机缩放）。 */
  rect: { x: number; y: number; width: number; height: number };
  /** 节点数据，画文字时用。 */
  node: StarNode;
}

/** 卡片层的固定像素尺寸与上限。 */
const CARD_WIDTH = 190;
const CARD_HEIGHT = 54;
const CARD_GAP = 10;
const MAX_CARDS = 48;
const EDGE_MARGIN = 8;

/**
 * 固定 2D 卡片层。
 *
 * 不继承 Starmap：Starmap 负责 WebGL 和相机，本类只消费投影结果，
 * 这样卡片逻辑可以单独测试和调整，不会把 50k 的渲染状态搅在一起。
 */
export class StarCards {
  private readonly canvas: HTMLCanvasElement;
  private readonly context: CanvasRenderingContext2D;

  /** 当前屏幕上的卡片；按优先级排序。 */
  private candidates: CardCandidate[] = [];

  /** 主题色，来自 App.vue 的 CSS 变量；用于卡片底色、边框和文字。 */
  private theme = {
    panelBg: "rgba(12, 24, 42, 0.90)",
    panelBorder: "rgba(90, 140, 200, 0.55)",
    title: "#CFE3FF",
    text: "#9FB8D8",
    subtle: "#6F8FB5",
    accent: "#8FD0FF",
  };

  /** 复用向量，避免在 50k 循环里每帧分配对象。 */
  private readonly projected = new THREE.Vector3();
  private readonly forward = new THREE.Vector3();

  /** 上一次覆盖层尺寸，用于自动 resize。 */
  private width = 0;
  private height = 0;

  constructor(canvas: HTMLCanvasElement) {
    this.canvas = canvas;
    const context = canvas.getContext('2d');
    if (!context) {
      throw new Error('StarCards: 2D canvas context unavailable');
    }

    this.context = context;
  }

  /**
   * 根据节点世界坐标更新卡片候选并绘制。
   *
   * 节点位置来自 Starmap 的本地坐标，需要先经过 `group.matrixWorld`
   * 变成世界坐标。这里只做：
   * - 相机前方 + 视锥判断；
   * - 距离筛选；
   * - 按优先级排序；
   * - 屏幕矩形避让。
   */
  update(
    camera: THREE.PerspectiveCamera,
    group: THREE.Group,
    positions: Float32Array,
    nodes: readonly (StarNode | undefined)[],
    width: number,
    height: number,
    options: CardOptions,
  ): void {
    if (width !== this.width || height !== this.height) {
      this.resize(width, height);
    }

    this.candidates = [];
    if (!options.enabled || options.distance <= 0 || width <= 0 || height <= 0) {
      this.draw(width, height, options);
      return;
    }

    // matrixWorld 已经把 group 的旋转与平移算进去；节点本地坐标直接乘它。
    group.updateMatrixWorld();
    const matrix = group.matrixWorld.elements;
    const cameraPosition = camera.position;
    camera.getWorldDirection(this.forward);

    const accepted: CardCandidate[] = [];
    for (let index = 0; index < nodes.length; index++) {
      const node = nodes[index];
      if (!node) {
        continue;
      }

      const offset = index * 3;
      if (offset + 2 >= positions.length) {
        break;
      }

      const localX = positions[offset];
      const localY = positions[offset + 1];
      const localZ = positions[offset + 2];

      const x = matrix[0] * localX + matrix[4] * localY + matrix[8] * localZ + matrix[12];
      const y = matrix[1] * localX + matrix[5] * localY + matrix[9] * localZ + matrix[13];
      const z = matrix[2] * localX + matrix[6] * localY + matrix[10] * localZ + matrix[14];

      // 相机后方不显示；否则投影结果会翻转。
      const dx = x - cameraPosition.x;
      const dy = y - cameraPosition.y;
      const dz = z - cameraPosition.z;
      const distance = Math.hypot(dx, dy, dz);
      if (distance > options.distance ||
          dx * this.forward.x + dy * this.forward.y + dz * this.forward.z <= 0) {
        continue;
      }

      // 投影到 NDC；只有落在视口内的节点才需要卡片。
      this.projected.set(x, y, z).project(camera);
      if (this.projected.z < -1 || this.projected.z > 1 ||
          Math.abs(this.projected.x) > 1 || Math.abs(this.projected.y) > 1) {
        continue;
      }

      const screenX = (this.projected.x * 0.5 + 0.5) * width;
      const screenY = (-this.projected.y * 0.5 + 0.5) * height;

      accepted.push({
        index,
        x: screenX,
        y: screenY,
        distance,
        rect: this.rectFor(screenX, screenY, width, height),
        node,
      });
    }

    // 选中优先，其次距离近；排序稳定，避免每帧换位。
    accepted.sort((a, b) => {
      const aSelected = a.node.sha === options.selectedSha;
      const bSelected = b.node.sha === options.selectedSha;
      if (aSelected !== bSelected) {
        return aSelected ? -1 : 1;
      }
      return a.distance - b.distance;
    });

    const placed: CardCandidate[] = [];
    for (const candidate of accepted) {
      if (placed.length >= MAX_CARDS) {
        break;
      }
      if (placed.some((other) => this.overlaps(candidate.rect, other.rect))) {
        continue;
      }
      placed.push(candidate);
    }

    this.candidates = placed;
    this.draw(width, height, options);
  }

  /** 屏幕坐标命中测试：返回节点下标或 null。 */
  hitTest(x: number, y: number): number | null {
    for (const candidate of this.candidates) {
      const rect = candidate.rect;
      if (x >= rect.x && x <= rect.x + rect.width &&
          y >= rect.y && y <= rect.y + rect.height) {
        return candidate.index;
      }
    }
    return null;
  }

  /** 当前显示的卡片，供调试或测试读取。 */
  getCards(): readonly CardCandidate[] {
    return this.candidates;
  }

  /** 由 App 注入当前主题色；颜色变化时下一帧生效。 */
  setTheme(theme: Partial<typeof this.theme>): void {
    this.theme = { ...this.theme, ...theme };
  }

  private resize(width: number, height: number): void {
    const dpr = Math.min(window.devicePixelRatio || 1, 2);
    this.width = width;
    this.height = height;
    this.canvas.width = Math.max(1, Math.floor(width * dpr));
    this.canvas.height = Math.max(1, Math.floor(height * dpr));
    this.canvas.style.width = `${width}px`;
    this.canvas.style.height = `${height}px`;
    this.context.setTransform(dpr, 0, 0, dpr, 0, 0);
    this.candidates = [];
  }

  private draw(width: number, height: number, options: CardOptions): void {
    const ctx = this.context;
    ctx.clearRect(0, 0, width, height);

    ctx.font = "12px 'Segoe UI', 'Microsoft YaHei', sans-serif";
    ctx.textBaseline = 'alphabetic';

    for (const candidate of this.candidates) {
      const rect = candidate.rect;
      const selected = candidate.node.sha === options.selectedSha;

      ctx.beginPath();
      this.roundedRect(ctx, rect.x, rect.y, rect.width, rect.height, 6);
      ctx.fillStyle = this.theme.panelBg;
      ctx.fill();
      ctx.strokeStyle = selected ? this.theme.accent : this.theme.panelBorder;
      ctx.lineWidth = selected ? 1.5 : 1;
      ctx.stroke();

      ctx.fillStyle = this.theme.title;
      ctx.fillText(candidate.node.sha.slice(0, 7), rect.x + 8, rect.y + 16);
      ctx.fillStyle = this.theme.text;
      ctx.fillText(this.truncate(candidate.node.message, 26), rect.x + 8, rect.y + 32);
      ctx.fillStyle = this.theme.subtle;
      ctx.fillText(candidate.node.authorName.slice(0, 18), rect.x + 8, rect.y + 47);
    }
  }

  private roundedRect(
    ctx: CanvasRenderingContext2D,
    x: number,
    y: number,
    width: number,
    height: number,
    radius: number,
  ): void {
    ctx.moveTo(x + radius, y);
    ctx.lineTo(x + width - radius, y);
    ctx.quadraticCurveTo(x + width, y, x + width, y + radius);
    ctx.lineTo(x + width, y + height - radius);
    ctx.quadraticCurveTo(x + width, y + height, x + width - radius, y + height);
    ctx.lineTo(x + radius, y + height);
    ctx.quadraticCurveTo(x, y + height, x, y + height - radius);
    ctx.lineTo(x, y + radius);
    ctx.quadraticCurveTo(x, y, x + radius, y);
    ctx.closePath();
  }

  private rectFor(screenX: number, screenY: number, width: number, height: number) {
    let x = screenX + CARD_GAP;
    let y = screenY - CARD_HEIGHT / 2;

    if (x + CARD_WIDTH > width - EDGE_MARGIN) {
      x = screenX - CARD_WIDTH - CARD_GAP;
    }
    if (x < EDGE_MARGIN) {
      x = EDGE_MARGIN;
    }
    if (y < EDGE_MARGIN) {
      y = EDGE_MARGIN;
    }
    if (y + CARD_HEIGHT > height - EDGE_MARGIN) {
      y = height - CARD_HEIGHT - EDGE_MARGIN;
    }

    return { x, y, width: CARD_WIDTH, height: CARD_HEIGHT };
  }

  private overlaps(
    a: { x: number; y: number; width: number; height: number },
    b: { x: number; y: number; width: number; height: number },
  ): boolean {
    return a.x < b.x + b.width &&
      a.x + a.width > b.x &&
      a.y < b.y + b.height &&
      a.y + a.height > b.y;
  }

  private truncate(value: string, maxLength: number): string {
    return value.length > maxLength ? `${value.slice(0, maxLength - 1)}…` : value;
  }
}
