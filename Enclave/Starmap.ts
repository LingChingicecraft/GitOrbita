import * as THREE from 'three';
import type { ParamsMessage, StarEdge, StarNode } from './protocol';
import type { CardOptions, StarCards } from './StarCards';
import { StarInteraction } from './StarInteraction';

export type PanDirection = 'up' | 'down' | 'left' | 'right';

const DEFAULT_PALETTE = [
  '#FF6B6B', '#FFD166', '#7EE787', '#4DD0E1',
  '#8AB4FF', '#C792EA', '#FF9F80', '#A0E7A0',
];

const POINT_VERTEX = `
  uniform float uSize;
  uniform float uGlowRadius;
  attribute vec3 aColor;
  varying vec3 vColor;
  void main() {
    vColor = aColor;
    vec4 mv = modelViewMatrix * vec4(position, 1.0);
    float spriteScale = max(1.0, uGlowRadius);
    gl_PointSize = uSize * spriteScale * (300.0 / max(0.1, -mv.z));
    gl_Position = projectionMatrix * mv;
  }
`;

const POINT_FRAGMENT = `
  uniform float uGlowRadius;
  varying vec3 vColor;
  void main() {
    vec2 d = gl_PointCoord - vec2(0.5);
    float r = length(d) * 2.0;
    if (r > 1.0) discard;
    float gr = uGlowRadius;
    float coreLimit = gr > 1.0 ? 1.0 / gr : 1.0;
    float glow = gr > 0.0 ? 1.0 : 0.0;
    float core = 1.0 - smoothstep(coreLimit * 0.75, coreLimit, r);
    float halo = 1.0 - smoothstep(coreLimit, 1.0, r);
    float alpha = core * 0.95 + halo * glow * 0.25;
    vec3 col = vColor * (0.8 + glow * 0.6 * core);
    gl_FragColor = vec4(col, alpha);
  }
`;

const TRAIL_VERTEX = `
  uniform float uTrailLength;
  attribute vec3 aColor;
  attribute vec3 aTangent;
  attribute float aSide;
  varying vec3 vColor;
  varying float vFade;
  void main() {
    vec3 p = position + aTangent * (aSide * uTrailLength);
    vColor = aColor;
    vFade = 1.0 - aSide;
    gl_Position = projectionMatrix * modelViewMatrix * vec4(p, 1.0);
  }
`;

const TRAIL_FRAGMENT = `
  uniform float uOpacity;
  varying vec3 vColor;
  varying float vFade;
  void main() {
    gl_FragColor = vec4(vColor, vFade * uOpacity);
  }
`;

export class Starmap {
  private readonly renderer: THREE.WebGLRenderer;
  private readonly scene: THREE.Scene;
  private readonly camera: THREE.PerspectiveCamera;
  private readonly group: THREE.Group;

  private points?: THREE.Points;
  private mainPoints?: THREE.Points;
  private forkPoints?: THREE.Points;
  private lines?: THREE.LineSegments;
  private mergeLines?: THREE.LineSegments;
  private trails?: THREE.LineSegments;

  private nodePositions?: Float32Array;
  private nodeColors?: Float32Array;
  private mainPositions?: Float32Array;
  private mainColors?: Float32Array;
  private forkPositions?: Float32Array;
  private forkColors?: Float32Array;
  private trailPositions?: Float32Array;
  private trailColors?: Float32Array;
  private trailTangents?: Float32Array;
  private trailSides?: Float32Array;
  private edgePositions?: Float32Array;
  private edgeColors?: Float32Array;
  private mergePositions?: Float32Array;

  private nodeCount = 0;
  private edgeCount = 0;
  private drawnNodes = 0;
  private drawnEdges = 0;
  private drawnMain = 0;
  private drawnForks = 0;
  private drawnMerges = 0;
  private drawnTrails = 0;
  private readonly forkSeen = new Set<number>();

  private nodesByIndex: (StarNode | undefined)[] = [];
  private edgeList: StarEdge[] = [];

  private pointSizeValue = 0.012;
  private mainPointSizeValue = 0.02;
  private forkPointSizeValue = 0.03;
  private pointColorValue = '#8FD0FF';
  private mainPointColorValue = '#E8F4FF';
  private lineColorValue = '#2A5D8F';
  private lineOpacityValue = 0.35;
  private mergeLineColorValue = '#233A55';
  private mergeLineOpacityValue = 0.25;
  private palette: string[] = [...DEFAULT_PALETTE];

  private glowRadiusValue = 0.0;
  private trailLengthValue = 0.0;
  private trailOpacityValue = 0.65;


  private zoomMinValue = 0.15;
  private zoomMaxValue = 12;
  private rotateSensitivityValue = 0.005;
  private coordinateScaleValue = 2.2;

  private panXValue = 0;
  private panYValue = 0;
  private lastFrameAt = performance.now();
  private frames = 0;
  private lastFpsAt = performance.now();
  public fps = 0;

  private dragging = false;
  private lastX = 0;
  private lastY = 0;

  /** 视口尺寸，供卡片层做投影；在 resize 时更新。 */
  private viewWidth = 0;
  private viewHeight = 0;

  /** 每帧渲染后回调；卡片层用它同步相机位置。 */
  public onFrame?: () => void;

  /** 卡片命中测试；由 App 注入，避免 Starmap 直接依赖卡片层实现。 */
  public cardHitTest?: (x: number, y: number) => number | null;

  /** 单击节点（或卡片）后的回调。 */
  public onNodeClick?: (node: StarNode, index: number) => void;

  /** 双击节点（或卡片）后的回调。 */
  public onNodeDoubleClick?: (node: StarNode, index: number) => void;

  /** 指针手势状态机：区分拖拽、单击、双击。 */
  private readonly interaction = new StarInteraction();

  constructor(private readonly canvas: HTMLCanvasElement) {
    this.renderer = new THREE.WebGLRenderer({ canvas, antialias: true, alpha: false });
    this.renderer.setPixelRatio(Math.min(window.devicePixelRatio || 1, 2));
    this.renderer.setClearColor(0x05070c, 1);

    this.scene = new THREE.Scene();
    this.camera = new THREE.PerspectiveCamera(50, 1, 0.1, 100);
    this.camera.position.set(0, 0, 2.8);

    this.group = new THREE.Group();
    this.scene.add(this.group);

    this.bindInput();
    this.resize();
    window.addEventListener('resize', this.resize);
    requestAnimationFrame(this.animate);
  }

  preallocate(nodeCount: number, edgeCount: number): void {
    this.disposeObjects();

    this.nodeCount = nodeCount;
    this.edgeCount = edgeCount;
    this.drawnNodes = 0;
    this.drawnEdges = 0;
    this.drawnMain = 0;
    this.drawnForks = 0;
    this.drawnMerges = 0;
    this.drawnTrails = 0;
    this.forkSeen.clear();
    this.nodesByIndex = new Array(nodeCount);
    this.edgeList = [];

    this.nodePositions = new Float32Array(nodeCount * 3);
    this.nodeColors = new Float32Array(nodeCount * 3);
    this.points = this.createPointLayer(
      this.nodePositions,
      this.nodeColors,
      this.pointSizeValue,
      null,
    );

    this.mainPositions = new Float32Array(nodeCount * 3);
    this.mainColors = new Float32Array(nodeCount * 3);
    this.mainPoints = this.createPointLayer(
      this.mainPositions,
      this.mainColors,
      this.mainPointSizeValue,
      this.mainPointColorValue,
    );

    this.forkPositions = new Float32Array(nodeCount * 3);
    this.forkColors = new Float32Array(nodeCount * 3);
    this.forkPoints = this.createPointLayer(
      this.forkPositions,
      this.forkColors,
      this.forkPointSizeValue,
      this.mainPointColorValue,
    );

    this.edgePositions = new Float32Array(edgeCount * 6);
    this.edgeColors = new Float32Array(edgeCount * 6);
    const lineGeometry = new THREE.BufferGeometry();
    const lineAttribute = new THREE.BufferAttribute(this.edgePositions, 3);
    lineAttribute.setUsage(THREE.DynamicDrawUsage);
    lineGeometry.setAttribute('position', lineAttribute);
    const lineColorAttribute = new THREE.BufferAttribute(this.edgeColors, 3);
    lineColorAttribute.setUsage(THREE.DynamicDrawUsage);
    lineGeometry.setAttribute('color', lineColorAttribute);
    lineGeometry.setDrawRange(0, 0);

    this.lines = new THREE.LineSegments(
      lineGeometry,
      new THREE.LineBasicMaterial({
        vertexColors: true,
        transparent: true,
        opacity: this.lineOpacityValue,
      }),
    );
    this.lines.frustumCulled = false;
    this.group.add(this.lines);

    this.mergePositions = new Float32Array(edgeCount * 6);
    const mergeGeometry = new THREE.BufferGeometry();
    const mergeAttribute = new THREE.BufferAttribute(this.mergePositions, 3);
    mergeAttribute.setUsage(THREE.DynamicDrawUsage);
    mergeGeometry.setAttribute('position', mergeAttribute);
    mergeGeometry.setDrawRange(0, 0);

    this.mergeLines = new THREE.LineSegments(
      mergeGeometry,
      new THREE.LineBasicMaterial({
        color: this.mergeLineColorValue,
        transparent: true,
        opacity: this.mergeLineOpacityValue,
      }),
    );
    this.mergeLines.frustumCulled = false;
    this.group.add(this.mergeLines);

    this.trailPositions = new Float32Array(nodeCount * 6);
    this.trailColors = new Float32Array(nodeCount * 6);
    this.trailTangents = new Float32Array(nodeCount * 6);
    this.trailSides = new Float32Array(nodeCount * 2);

    const trailGeometry = new THREE.BufferGeometry();
    const trailPositionAttribute = new THREE.BufferAttribute(this.trailPositions, 3);
    trailPositionAttribute.setUsage(THREE.DynamicDrawUsage);
    trailGeometry.setAttribute('position', trailPositionAttribute);
    const trailColorAttribute = new THREE.BufferAttribute(this.trailColors, 3);
    trailColorAttribute.setUsage(THREE.DynamicDrawUsage);
    trailGeometry.setAttribute('aColor', trailColorAttribute);
    const trailTangentAttribute = new THREE.BufferAttribute(this.trailTangents, 3);
    trailTangentAttribute.setUsage(THREE.DynamicDrawUsage);
    trailGeometry.setAttribute('aTangent', trailTangentAttribute);
    const trailSideAttribute = new THREE.BufferAttribute(this.trailSides, 1);
    trailSideAttribute.setUsage(THREE.DynamicDrawUsage);
    trailGeometry.setAttribute('aSide', trailSideAttribute);
    trailGeometry.setDrawRange(0, 0);

    this.trails = new THREE.LineSegments(
      trailGeometry,
      new THREE.ShaderMaterial({
        uniforms: {
          uTrailLength: { value: this.trailLengthValue },
          uOpacity: { value: this.trailOpacityValue },
        },
        vertexShader: TRAIL_VERTEX,
        fragmentShader: TRAIL_FRAGMENT,
        transparent: true,
        depthWrite: false,
        blending: THREE.AdditiveBlending,
      }),
    );
    this.trails.frustumCulled = false;
    this.trails.visible = this.trailLengthValue > 0;
    this.group.add(this.trails);

    this.updateEffectState();
  }

  private createPointLayer(
    positions: Float32Array,
    colors: Float32Array,
    size: number,
    uniformColor: string | null,
  ): THREE.Points {
    const geometry = new THREE.BufferGeometry();
    const positionAttribute = new THREE.BufferAttribute(positions, 3);
    positionAttribute.setUsage(THREE.DynamicDrawUsage);
    geometry.setAttribute('position', positionAttribute);

    const colorAttribute = new THREE.BufferAttribute(colors, 3);
    colorAttribute.setUsage(THREE.DynamicDrawUsage);
    geometry.setAttribute('aColor', colorAttribute);
    geometry.setDrawRange(0, 0);

    const points = new THREE.Points(
      geometry,
      new THREE.ShaderMaterial({
        uniforms: {
          uSize: { value: size },
          uGlowRadius: { value: this.glowRadiusValue },
          uColor: { value: new THREE.Color(uniformColor ?? '#FFFFFF') },
        },
        vertexShader: POINT_VERTEX,
        fragmentShader: POINT_FRAGMENT,
        transparent: true,
        depthWrite: false,
        blending: this.glowRadiusValue > 0 ? THREE.AdditiveBlending : THREE.NormalBlending,
      }),
    );
    points.frustumCulled = false;
    this.group.add(points);
    return points;
  }

  addChunk(nodes: StarNode[], edges: StarEdge[]): void {
    if (
      !this.nodePositions ||
      !this.nodeColors ||
      !this.mainPositions ||
      !this.mainColors ||
      !this.forkPositions ||
      !this.forkColors ||
      !this.trailPositions ||
      !this.trailColors ||
      !this.trailTangents ||
      !this.trailSides ||
      !this.edgePositions ||
      !this.edgeColors ||
      !this.mergePositions
    ) {
      return;
    }

    for (const node of nodes) {
      const offset = node.index * 3;
      if (offset + 2 >= this.nodePositions.length) {
        continue;
      }

      this.writePosition(this.nodePositions, offset, node);
      const color = this.nodeColor(node);
      this.writeColor(this.nodeColors, offset, color);
      this.nodesByIndex[node.index] = node;

      if (node.colorKey === 0) {
        const mainOffset = this.drawnMain * 3;
        if (mainOffset + 2 < this.mainPositions.length) {
          this.writePosition(this.mainPositions, mainOffset, node);
          this.writeColor(this.mainColors, mainOffset, new THREE.Color(this.mainPointColorValue));
          this.drawnMain++;
        }
      }

      this.writeTrail(node, color);
    }

    this.drawnNodes = Math.min(this.drawnNodes + nodes.length, this.nodeCount);
    this.updatePoints();

    for (const edge of edges) {
      const kind = edge.kind ?? 0;
      const child = edge.a * 3;
      const parent = edge.b * 3;

      if (kind === 0) {
        const offset = this.drawnEdges * 6;
        if (offset + 5 >= this.edgePositions.length) {
          break;
        }

        this.edgePositions[offset] = this.nodePositions[child];
        this.edgePositions[offset + 1] = this.nodePositions[child + 1];
        this.edgePositions[offset + 2] = this.nodePositions[child + 2];
        this.edgePositions[offset + 3] = this.nodePositions[parent];
        this.edgePositions[offset + 4] = this.nodePositions[parent + 1];
        this.edgePositions[offset + 5] = this.nodePositions[parent + 2];

        const childNode = this.nodesByIndex[edge.a];
        this.writeColor(this.edgeColors, offset, this.nodeColor(childNode));
        this.writeColor(this.edgeColors, offset + 3, this.nodeColor(childNode));
        this.drawnEdges++;
      } else {
        const offset = this.drawnMerges * 6;
        if (offset + 5 >= this.mergePositions.length) {
          break;
        }

        this.mergePositions[offset] = this.nodePositions[child];
        this.mergePositions[offset + 1] = this.nodePositions[child + 1];
        this.mergePositions[offset + 2] = this.nodePositions[child + 2];
        this.mergePositions[offset + 3] = this.nodePositions[parent];
        this.mergePositions[offset + 4] = this.nodePositions[parent + 1];
        this.mergePositions[offset + 5] = this.nodePositions[parent + 2];
        this.drawnMerges++;

        if (kind === 1 && !this.forkSeen.has(edge.b)) {
          this.forkSeen.add(edge.b);
          const forkOffset = this.drawnForks * 3;
          if (forkOffset + 2 < this.forkPositions.length) {
            this.writePositionAt(this.forkPositions, forkOffset, this.nodePositions[parent], this.nodePositions[parent + 1], this.nodePositions[parent + 2]);
            this.writeColor(this.forkColors, forkOffset, new THREE.Color(this.mainPointColorValue));
            this.drawnForks++;
          }
        }
      }
    }

    this.edgeList.push(...edges);
    this.updateLines();
  }

  private writeTrail(node: StarNode, color: THREE.Color): void {
    if (!this.trailPositions || !this.trailColors || !this.trailTangents || !this.trailSides || !this.nodePositions) {
      return;
    }

    const base = this.drawnTrails * 6;
    if (base + 5 >= this.trailPositions.length) {
      return;
    }

    const offset = node.index * 3;
    const x = this.nodePositions[offset];
    const y = this.nodePositions[offset + 1];
    const z = this.nodePositions[offset + 2];
    const length = Math.hypot(x, z);
    const tx = length > 0.0001 ? -z / length : 1;
    const tz = length > 0.0001 ? x / length : 0;

    for (let side = 0; side < 2; side++) {
      const vertex = base + side * 3;
      this.trailPositions[vertex] = x;
      this.trailPositions[vertex + 1] = y;
      this.trailPositions[vertex + 2] = z;
      this.trailTangents[vertex] = tx;
      this.trailTangents[vertex + 1] = 0;
      this.trailTangents[vertex + 2] = tz;
      this.trailColors[vertex] = color.r;
      this.trailColors[vertex + 1] = color.g;
      this.trailColors[vertex + 2] = color.b;
      this.trailSides[this.drawnTrails * 2 + side] = side;
    }

    this.drawnTrails++;
  }

  public setGlowRadius(radius: number): void {
    this.glowRadiusValue = Math.min(64, Math.max(0, radius));
    this.updateEffectState();
  }

  public setTrailLength(length: number): void {
    this.trailLengthValue = Math.min(10, Math.max(0, length));
    this.updateEffectState();
  }

  private updateEffectState(): void {
    for (const points of [this.points, this.mainPoints, this.forkPoints]) {
      if (!points) {
        continue;
      }

      const material = points.material as THREE.ShaderMaterial;
      material.uniforms.uGlowRadius.value = this.glowRadiusValue;
      material.blending = this.glowRadiusValue > 0
        ? THREE.AdditiveBlending
        : THREE.NormalBlending;
      material.needsUpdate = true;
    }

    if (this.trails) {
      this.trails.visible = this.trailLengthValue > 0;
    }
  }

  public setPanVector(x: number, y: number): void {
    const length = Math.hypot(x, y);
    if (length > 1) {
      x /= length;
      y /= length;
    }

    this.panXValue = x;
    this.panYValue = y;
  }

  public nudgeVector(x: number, y: number): void {
    const length = Math.hypot(x, y);
    if (length < 0.0001) {
      return;
    }

    const scale = 0.04 / Math.max(1, length);
    this.group.position.x += x * scale;
    this.group.position.y += y * scale;
  }

  public resetPan(): void {
    this.panXValue = 0;
    this.panYValue = 0;
    this.group.position.x = 0;
    this.group.position.y = 0;
  }

  public applyParams(params: ParamsMessage): void {
    this.pointSizeValue = params.pointSize;
    this.mainPointSizeValue = params.mainPointSize;
    this.forkPointSizeValue = params.forkPointSize;
    this.pointColorValue = params.pointColor;
    this.mainPointColorValue = params.mainPointColor;
    this.lineColorValue = params.lineColor;
    this.lineOpacityValue = params.lineOpacity;
    this.mergeLineColorValue = params.mergeLineColor;
    this.mergeLineOpacityValue = params.mergeLineOpacity;
    this.palette = params.branchPalette?.length ? params.branchPalette : [...DEFAULT_PALETTE];
    this.zoomMinValue = params.zoomMin;
    this.zoomMaxValue = params.zoomMax;
    this.rotateSensitivityValue = params.rotateSensitivity;
    this.coordinateScaleValue = params.coordinateScale;
    this.glowRadiusValue = params.glowRadius ?? 0;
    this.trailLengthValue = params.trailLength ?? 0;

    if (this.points) {
      const material = this.points.material as THREE.ShaderMaterial;
      material.uniforms.uSize.value = params.pointSize;
    }

    if (this.mainPoints) {
      const material = this.mainPoints.material as THREE.ShaderMaterial;
      material.uniforms.uSize.value = params.mainPointSize;
    }

    if (this.forkPoints) {
      const material = this.forkPoints.material as THREE.ShaderMaterial;
      material.uniforms.uSize.value = params.forkPointSize;
    }

    if (this.lines) {
      const material = this.lines.material as THREE.LineBasicMaterial;
      material.opacity = params.lineOpacity;
    }

    if (this.mergeLines) {
      const material = this.mergeLines.material as THREE.LineBasicMaterial;
      material.color.set(params.mergeLineColor);
      material.opacity = params.mergeLineOpacity;
    }

    this.recolor();
    this.updateEffectState();

    this.camera.position.z = Math.min(
      params.zoomMax,
      Math.max(params.zoomMin, params.cameraZ),
    );
  }

  private recolor(): void {
    if (!this.nodeColors || !this.edgeColors || !this.trailColors) {
      return;
    }

    for (let i = 0; i < this.nodesByIndex.length; i++) {
      const node = this.nodesByIndex[i];
      if (node) {
        const color = this.nodeColor(node);
        this.writeColor(this.nodeColors, i * 3, color);
        this.writeColor(this.trailColors, i * 6, color);
        this.writeColor(this.trailColors, i * 6 + 3, color);
      }
    }

    let offset = 0;
    for (const edge of this.edgeList) {
      if ((edge.kind ?? 0) !== 0) {
        continue;
      }

      const childNode = this.nodesByIndex[edge.a];
      this.writeColor(this.edgeColors, offset, this.nodeColor(childNode));
      this.writeColor(this.edgeColors, offset + 3, this.nodeColor(childNode));
      offset += 6;
    }

    for (const object of [this.points, this.trails]) {
      const geometry = object?.geometry;
      if (geometry) {
        const attribute = geometry.getAttribute('aColor') as THREE.BufferAttribute;
        attribute.needsUpdate = true;
      }
    }

    if (this.lines) {
      (this.lines.geometry.getAttribute('color') as THREE.BufferAttribute).needsUpdate = true;
    }
  }

  private updatePoints(): void {
    if (!this.points) {
      return;
    }

    const geometry = this.points.geometry;
    geometry.setDrawRange(0, this.drawnNodes);
    (geometry.getAttribute('position') as THREE.BufferAttribute).needsUpdate = true;
    (geometry.getAttribute('aColor') as THREE.BufferAttribute).needsUpdate = true;

    const mainGeometry = this.mainPoints?.geometry;
    if (mainGeometry) {
      mainGeometry.setDrawRange(0, this.drawnMain);
      (mainGeometry.getAttribute('position') as THREE.BufferAttribute).needsUpdate = true;
      (mainGeometry.getAttribute('aColor') as THREE.BufferAttribute).needsUpdate = true;
    }

    const forkGeometry = this.forkPoints?.geometry;
    if (forkGeometry) {
      forkGeometry.setDrawRange(0, this.drawnForks);
      (forkGeometry.getAttribute('position') as THREE.BufferAttribute).needsUpdate = true;
      (forkGeometry.getAttribute('aColor') as THREE.BufferAttribute).needsUpdate = true;
    }

    const trailGeometry = this.trails?.geometry;
    if (trailGeometry) {
      trailGeometry.setDrawRange(0, this.drawnTrails * 2);
      (trailGeometry.getAttribute('position') as THREE.BufferAttribute).needsUpdate = true;
      (trailGeometry.getAttribute('aColor') as THREE.BufferAttribute).needsUpdate = true;
      (trailGeometry.getAttribute('aTangent') as THREE.BufferAttribute).needsUpdate = true;
      (trailGeometry.getAttribute('aSide') as THREE.BufferAttribute).needsUpdate = true;
    }
  }

  private updateLines(): void {
    if (this.lines) {
      const geometry = this.lines.geometry;
      geometry.setDrawRange(0, this.drawnEdges * 2);
      (geometry.getAttribute('position') as THREE.BufferAttribute).needsUpdate = true;
      (geometry.getAttribute('color') as THREE.BufferAttribute).needsUpdate = true;
    }

    if (this.mergeLines) {
      const geometry = this.mergeLines.geometry;
      geometry.setDrawRange(0, this.drawnMerges * 2);
      (geometry.getAttribute('position') as THREE.BufferAttribute).needsUpdate = true;
    }
  }

  private writePosition(target: Float32Array, offset: number, node: StarNode): void {
    target[offset] = (node.x - 0.5) * this.coordinateScaleValue;
    target[offset + 1] = (node.y - 0.5) * this.coordinateScaleValue;
    target[offset + 2] = (node.z - 0.5) * this.coordinateScaleValue;
  }

  private writePositionAt(target: Float32Array, offset: number, x: number, y: number, z: number): void {
    target[offset] = x;
    target[offset + 1] = y;
    target[offset + 2] = z;
  }

  private writeColor(target: Float32Array, offset: number, color: THREE.Color): void {
    target[offset] = color.r;
    target[offset + 1] = color.g;
    target[offset + 2] = color.b;
  }

  private nodeColor(node: StarNode | undefined): THREE.Color {
    if (!node) {
      return new THREE.Color(this.lineColorValue);
    }

    if (node.colorKey === 0) {
      return new THREE.Color(this.mainPointColorValue);
    }

    const index = (node.colorKey - 1) % this.palette.length;
    return new THREE.Color(this.palette[index]);
  }

  private readonly animate = (time: number = performance.now()): void => {
    requestAnimationFrame(this.animate);

    const delta = Math.min(0.05, (time - this.lastFrameAt) / 1000);
    this.lastFrameAt = time;
    if (this.panXValue !== 0 || this.panYValue !== 0) {
      this.group.position.x += this.panXValue * delta * 1.2;
      this.group.position.y += this.panYValue * delta * 1.2;
    }

    this.frames++;
    const now = performance.now();
    if (now - this.lastFpsAt >= 500) {
      this.fps = Math.round((this.frames * 1000) / (now - this.lastFpsAt));
      this.frames = 0;
      this.lastFpsAt = now;
    }

    this.renderer.render(this.scene, this.camera);
    this.onFrame?.();
  };

  private readonly resize = (): void => {
    const width = this.canvas.clientWidth || window.innerWidth;
    const height = this.canvas.clientHeight || window.innerHeight;
    this.viewWidth = width;
    this.viewHeight = height;
    this.renderer.setSize(width, height, false);
    this.camera.aspect = width / Math.max(height, 1);
    this.camera.updateProjectionMatrix();
  };

  /**
   * 把当前相机、组变换和节点本地坐标交给卡片层。
   *
   * 卡片层只读这些数据，不修改 WebGL 状态；这样卡片和星点渲染互不干扰。
   */
  public updateCards(cards: StarCards, options: CardOptions): void {
    if (!this.nodePositions || this.viewWidth <= 0 || this.viewHeight <= 0) {
      return;
    }

    cards.update(
      this.camera,
      this.group,
      this.nodePositions,
      this.nodesByIndex,
      this.viewWidth,
      this.viewHeight,
      options,
    );
  }

  /**
   * 屏幕坐标拾取最近的星点。
   *
   * 只在 pointerup 时调用，不在每帧执行；50k 节点的一次线性扫描可以接受。
   * 返回节点下标，没命中返回 null。
   */
  public pickNode(screenX: number, screenY: number): number | null {
    if (!this.nodePositions || this.viewWidth <= 0 || this.viewHeight <= 0) {
      return null;
    }

    this.group.updateMatrixWorld();
    const matrix = this.group.matrixWorld.elements;
    const cameraPosition = this.camera.position;
    const projected = new THREE.Vector3();
    const forward = new THREE.Vector3();
    this.camera.getWorldDirection(forward);

    let bestIndex: number | null = null;
    let bestDistanceSquared = 12 * 12;

    for (let index = 0; index < this.nodesByIndex.length; index++) {
      const node = this.nodesByIndex[index];
      if (!node) {
        continue;
      }

      const offset = index * 3;
      if (offset + 2 >= this.nodePositions.length) {
        break;
      }

      const localX = this.nodePositions[offset];
      const localY = this.nodePositions[offset + 1];
      const localZ = this.nodePositions[offset + 2];
      const x = matrix[0] * localX + matrix[4] * localY + matrix[8] * localZ + matrix[12];
      const y = matrix[1] * localX + matrix[5] * localY + matrix[9] * localZ + matrix[13];
      const z = matrix[2] * localX + matrix[6] * localY + matrix[10] * localZ + matrix[14];

      const dx = x - cameraPosition.x;
      const dy = y - cameraPosition.y;
      const dz = z - cameraPosition.z;
      if (dx * forward.x + dy * forward.y + dz * forward.z <= 0) {
        continue;
      }

      projected.set(x, y, z).project(this.camera);
      if (projected.z < -1 || projected.z > 1) {
        continue;
      }

      const nodeX = (projected.x * 0.5 + 0.5) * this.viewWidth;
      const nodeY = (-projected.y * 0.5 + 0.5) * this.viewHeight;
      const distanceSquared = (nodeX - screenX) ** 2 + (nodeY - screenY) ** 2;
      if (distanceSquared < bestDistanceSquared) {
        bestDistanceSquared = distanceSquared;
        bestIndex = index;
      }
    }

    return bestIndex;
  }
  private bindInput(): void {
    this.canvas.addEventListener('pointerdown', (event) => {
      this.interaction.pointerDown({ x: event.clientX, y: event.clientY, time: event.timeStamp });
      this.dragging = true;
      this.lastX = event.clientX;
      this.lastY = event.clientY;
      this.canvas.setPointerCapture(event.pointerId);
    });

    this.canvas.addEventListener('pointermove', (event) => {
      if (!this.dragging) {
        return;
      }

      const moved = this.interaction.pointerMove({ x: event.clientX, y: event.clientY, time: event.timeStamp });
      if (!moved) {
        return;
      }

      const dx = event.clientX - this.lastX;
      const dy = event.clientY - this.lastY;
      this.lastX = event.clientX;
      this.lastY = event.clientY;

      this.group.rotation.y += dx * this.rotateSensitivityValue;
      this.group.rotation.x += dy * this.rotateSensitivityValue;
    });

    this.canvas.addEventListener('pointerup', (event) => {
      this.dragging = false;
      this.canvas.releasePointerCapture(event.pointerId);

      const cardIndex = this.cardHitTest?.(event.clientX, event.clientY) ?? null;
      const nodeIndex = cardIndex ?? this.pickNode(event.clientX, event.clientY);
      const hit = {
        index: nodeIndex,
        source: cardIndex !== null ? 'card' as const : nodeIndex !== null ? 'node' as const : 'empty' as const,
      };
      const outcome = this.interaction.pointerUp(
        { x: event.clientX, y: event.clientY, time: event.timeStamp },
        hit,
      );

      if (outcome.type === 'click' && outcome.hit.index !== null) {
        const node = this.nodesByIndex[outcome.hit.index];
        if (node) {
          this.onNodeClick?.(node, outcome.hit.index);
        }
      } else if (outcome.type === 'double' && outcome.hit.index !== null) {
        const node = this.nodesByIndex[outcome.hit.index];
        if (node) {
          this.onNodeDoubleClick?.(node, outcome.hit.index);
        }
      }
    });

    this.canvas.addEventListener(
      'wheel',
      (event) => {
        event.preventDefault();
        this.camera.position.z = Math.min(
          this.zoomMaxValue,
          Math.max(this.zoomMinValue, this.camera.position.z + event.deltaY * 0.0015),
        );
      },
      { passive: false },
    );
  }

  private disposeObjects(): void {
    for (const object of [
      this.points,
      this.mainPoints,
      this.forkPoints,
      this.lines,
      this.mergeLines,
      this.trails,
    ]) {
      if (!object) {
        continue;
      }
      this.group.remove(object);
      object.geometry.dispose();
      (object.material as THREE.Material).dispose();
    }
    this.points = undefined;
    this.mainPoints = undefined;
    this.forkPoints = undefined;
    this.lines = undefined;
    this.mergeLines = undefined;
    this.trails = undefined;
  }
}
