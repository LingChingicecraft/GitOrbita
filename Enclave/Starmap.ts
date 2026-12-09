import * as THREE from 'three';
import type { ParamsMessage, StarEdge, StarNode } from './protocol';

export type PanDirection = 'up' | 'down' | 'left' | 'right';

const DEFAULT_PALETTE = [
  '#FF6B6B', '#FFD166', '#7EE787', '#4DD0E1',
  '#8AB4FF', '#C792EA', '#FF9F80', '#A0E7A0',
];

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

  private nodePositions?: Float32Array;
  private edgePositions?: Float32Array;
  private edgeColors?: Float32Array;
  private nodeColors?: Float32Array;
  private mainPositions?: Float32Array;
  private forkPositions?: Float32Array;
  private mergePositions?: Float32Array;

  private nodeCount = 0;
  private edgeCount = 0;
  private drawnNodes = 0;
  private drawnEdges = 0;
  private drawnMain = 0;
  private drawnForks = 0;
  private drawnMerges = 0;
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

  private zoomMinValue = 0.15;
  private zoomMaxValue = 12;
  private rotateSensitivityValue = 0.005;
  private coordinateScaleValue = 2.2;

  private panDirectionValue: PanDirection | null = null;
  private lastFrameAt = performance.now();
  private frames = 0;
  private lastFpsAt = performance.now();
  public fps = 0;

  private dragging = false;
  private lastX = 0;
  private lastY = 0;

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
    this.forkSeen.clear();
    this.nodesByIndex = new Array(nodeCount);
    this.edgeList = [];

    this.nodePositions = new Float32Array(nodeCount * 3);
    this.nodeColors = new Float32Array(nodeCount * 3);

    const geometry = new THREE.BufferGeometry();
    const attribute = new THREE.BufferAttribute(this.nodePositions, 3);
    attribute.setUsage(THREE.DynamicDrawUsage);
    geometry.setAttribute('position', attribute);
    const colorAttribute = new THREE.BufferAttribute(this.nodeColors, 3);
    colorAttribute.setUsage(THREE.DynamicDrawUsage);
    geometry.setAttribute('color', colorAttribute);
    geometry.setDrawRange(0, 0);

    this.points = new THREE.Points(
      geometry,
      new THREE.PointsMaterial({
        size: this.pointSizeValue,
        sizeAttenuation: true,
        transparent: true,
        opacity: 0.95,
        vertexColors: true,
      }),
    );
    this.points.frustumCulled = false;
    this.group.add(this.points);

    this.mainPositions = new Float32Array(nodeCount * 3);
    this.mainPoints = this.createPointsLayer(this.mainPositions, this.mainPointSizeValue, this.mainPointColorValue);

    this.forkPositions = new Float32Array(nodeCount * 3);
    this.forkPoints = this.createPointsLayer(this.forkPositions, this.forkPointSizeValue, this.mainPointColorValue);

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
  }

  private createPointsLayer(
    positions: Float32Array,
    size: number,
    color: string,
  ): THREE.Points {
    const geometry = new THREE.BufferGeometry();
    const attribute = new THREE.BufferAttribute(positions, 3);
    attribute.setUsage(THREE.DynamicDrawUsage);
    geometry.setAttribute('position', attribute);
    geometry.setDrawRange(0, 0);

    const points = new THREE.Points(
      geometry,
      new THREE.PointsMaterial({
        color,
        size,
        sizeAttenuation: true,
        transparent: true,
        opacity: 1,
      }),
    );
    points.frustumCulled = false;
    this.group.add(points);
    return points;
  }

  addChunk(nodes: StarNode[], edges: StarEdge[]): void {
    if (
      !this.nodePositions ||
      !this.edgePositions ||
      !this.edgeColors ||
      !this.nodeColors ||
      !this.points ||
      !this.lines ||
      !this.mainPoints ||
      !this.mainPositions ||
      !this.forkPoints ||
      !this.forkPositions ||
      !this.mergeLines ||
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
      this.writeColor(this.nodeColors, offset, this.nodeColor(node));
      this.nodesByIndex[node.index] = node;

      if (node.colorKey === 0) {
        const mainOffset = this.drawnMain * 3;
        if (mainOffset + 2 < this.mainPositions.length) {
          this.writePosition(this.mainPositions, mainOffset, node);
          this.drawnMain++;
        }
      }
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
            this.forkPositions[forkOffset] = this.nodePositions[parent];
            this.forkPositions[forkOffset + 1] = this.nodePositions[parent + 1];
            this.forkPositions[forkOffset + 2] = this.nodePositions[parent + 2];
            this.drawnForks++;
          }
        }
      }
    }

    this.edgeList.push(...edges);
    this.updateLines();
  }

  public setPanDirection(direction: PanDirection | null): void {
    this.panDirectionValue = direction;
  }

  public nudgePan(direction: PanDirection): void {
    this.pan(direction, 0.04);
  }

  public resetPan(): void {
    this.panDirectionValue = null;
    this.group.position.x = 0;
    this.group.position.y = 0;
  }

  private pan(direction: PanDirection, amount: number): void {
    switch (direction) {
      case 'up':
        this.group.position.y += amount;
        break;
      case 'down':
        this.group.position.y -= amount;
        break;
      case 'left':
        this.group.position.x -= amount;
        break;
      case 'right':
        this.group.position.x += amount;
        break;
    }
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

    if (this.points) {
      (this.points.material as THREE.PointsMaterial).size = params.pointSize;
    }

    if (this.mainPoints) {
      const material = this.mainPoints.material as THREE.PointsMaterial;
      material.size = params.mainPointSize;
      material.color.set(params.mainPointColor);
    }

    if (this.forkPoints) {
      const material = this.forkPoints.material as THREE.PointsMaterial;
      material.size = params.forkPointSize;
      material.color.set(params.mainPointColor);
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

    this.camera.position.z = Math.min(
      params.zoomMax,
      Math.max(params.zoomMin, params.cameraZ),
    );
  }

  private recolor(): void {
    if (!this.nodeColors || !this.edgeColors) {
      return;
    }

    for (let i = 0; i < this.nodesByIndex.length; i++) {
      const node = this.nodesByIndex[i];
      if (node) {
        this.writeColor(this.nodeColors, i * 3, this.nodeColor(node));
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

    const pointsGeometry = this.points?.geometry;
    const lineGeometry = this.lines?.geometry;
    pointsGeometry?.getAttribute('color')?.setUsage(THREE.DynamicDrawUsage);
    lineGeometry?.getAttribute('color')?.setUsage(THREE.DynamicDrawUsage);
    if (pointsGeometry) {
      (pointsGeometry.getAttribute('color') as THREE.BufferAttribute).needsUpdate = true;
    }
    if (lineGeometry) {
      (lineGeometry.getAttribute('color') as THREE.BufferAttribute).needsUpdate = true;
    }
  }

  private updatePoints(): void {
    if (!this.points) {
      return;
    }

    const geometry = this.points.geometry;
    geometry.setDrawRange(0, this.drawnNodes);
    (geometry.getAttribute('position') as THREE.BufferAttribute).needsUpdate = true;
    (geometry.getAttribute('color') as THREE.BufferAttribute).needsUpdate = true;

    const mainGeometry = this.mainPoints?.geometry;
    if (mainGeometry) {
      mainGeometry.setDrawRange(0, this.drawnMain);
      (mainGeometry.getAttribute('position') as THREE.BufferAttribute).needsUpdate = true;
    }

    const forkGeometry = this.forkPoints?.geometry;
    if (forkGeometry) {
      forkGeometry.setDrawRange(0, this.drawnForks);
      (forkGeometry.getAttribute('position') as THREE.BufferAttribute).needsUpdate = true;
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
    if (this.panDirectionValue) {
      this.pan(this.panDirectionValue, delta * 1.2);
    }

    this.frames++;
    const now = performance.now();
    if (now - this.lastFpsAt >= 500) {
      this.fps = Math.round((this.frames * 1000) / (now - this.lastFpsAt));
      this.frames = 0;
      this.lastFpsAt = now;
    }

    this.renderer.render(this.scene, this.camera);
  };

  private readonly resize = (): void => {
    const width = this.canvas.clientWidth || window.innerWidth;
    const height = this.canvas.clientHeight || window.innerHeight;
    this.renderer.setSize(width, height, false);
    this.camera.aspect = width / Math.max(height, 1);
    this.camera.updateProjectionMatrix();
  };

  private bindInput(): void {
    this.canvas.addEventListener('pointerdown', (event) => {
      this.dragging = true;
      this.lastX = event.clientX;
      this.lastY = event.clientY;
      this.canvas.setPointerCapture(event.pointerId);
    });

    this.canvas.addEventListener('pointermove', (event) => {
      if (!this.dragging) {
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
    for (const object of [this.points, this.mainPoints, this.forkPoints, this.lines, this.mergeLines]) {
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
  }
}
