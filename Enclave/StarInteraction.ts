/**
 * 星图交互状态机。
 *
 * 星图画布原本一按下就是拖拽旋转；双击跳转需要区分：
 * - 拖拽：移动超过阈值，只旋转星图；
 * - 单击：移动很小，选中节点或卡片；
 * - 双击：两次单击命中同一目标，触发导航。
 *
 * 状态机不依赖 Vue 和 Three.js，只接收屏幕坐标和命中结果，
 * 方便在浏览器或测试里单独验证。
 */

export interface PointerSample {
  /** 视口坐标（CSS 像素）。 */
  x: number;
  y: number;
  /** 事件时间，毫秒。 */
  time: number;
}

export interface HitResult {
  /** 命中的节点下标；空白为 null。 */
  index: number | null;
  /** 命中来源，仅用于调试和避免跨层误判。 */
  source: 'card' | 'node' | 'empty';
}

/** 一次 pointerup 的判定结果。 */
export type PointerOutcome =
  | { type: 'drag'; dx: number; dy: number }
  | { type: 'click'; hit: HitResult }
  | { type: 'double'; hit: HitResult }
  | { type: 'none' };

/** 拖拽阈值：超过后不再算点击。 */
const DRAG_THRESHOLD = 4;
/** 双击允许的最大间隔。 */
const DOUBLE_CLICK_INTERVAL = 300;
/** 两次点击允许的最大位置偏移。 */
const DOUBLE_CLICK_DISTANCE = 8;

/**
 * 把原始指针事件压成“拖拽 / 单击 / 双击”。
 *
 * 调用方只需要在 pointerdown / pointermove / pointerup 时喂入样本，
 * 并在 pointerup 时提供当前命中结果。
 */
export class StarInteraction {
  private down: PointerSample | null = null;
  private dragging = false;

  /** 上一次点击命中的目标和时间，用于识别双击。 */
  private lastClick: { hit: HitResult; time: number; x: number; y: number } | null = null;

  /** 按下时记录起点。 */
  pointerDown(sample: PointerSample): void {
    this.down = sample;
    this.dragging = false;
  }

  /**
   * 移动时判断是否进入拖拽。
   *
   * 返回 true 表示已经开始拖拽，调用方应旋转星图。
   */
  pointerMove(sample: PointerSample): boolean {
    if (!this.down) {
      return false;
    }

    if (Math.hypot(sample.x - this.down.x, sample.y - this.down.y) > DRAG_THRESHOLD) {
      this.dragging = true;
    }

    return this.dragging;
  }

  /**
   * 抬起时判定结果。
   *
   * 命中结果由调用方按“卡片 > 星点 > 空白”的顺序给出；
   * 这里只负责点击/双击语义，不关心底层是哪种对象。
   */
  pointerUp(sample: PointerSample, hit: HitResult): PointerOutcome {
    const down = this.down;
    this.down = null;

    if (!down) {
      return { type: 'none' };
    }

    if (this.dragging) {
      this.dragging = false;
      this.lastClick = null;
      return {
        type: 'drag',
        dx: sample.x - down.x,
        dy: sample.y - down.y,
      };
    }

    const now = sample.time;
    const previous = this.lastClick;
    if (previous &&
        previous.hit.index === hit.index &&
        previous.hit.source === hit.source &&
        now - previous.time <= DOUBLE_CLICK_INTERVAL &&
        Math.hypot(sample.x - previous.x, sample.y - previous.y) <= DOUBLE_CLICK_DISTANCE) {
      this.lastClick = null;
      return { type: 'double', hit };
    }

    this.lastClick = { hit, time: now, x: sample.x, y: sample.y };
    return { type: 'click', hit };
  }

  /** 取消当前手势，例如窗口失焦或切换仓库。 */
  cancel(): void {
    this.down = null;
    this.dragging = false;
    this.lastClick = null;
  }
}
