import * as THREE from 'three';
import type { ParamsMessage, StarEdge, StarNode } from './protocol';

export class Starmap {
  private readonly renderer: THREE.WebGLRenderer;
  private readonly scene: THREE.Scene;
  private readonly camera: THREE.PerspectiveCamera;
  private readonly group: THREE.Group;

  private points?: THREE.Points;
  private lines?: THREE.LineSegments;
  private nodePositions?: Float32Array;
  private edgePositions?: Float32Array;

  private nodeCount = 0;
  private edgeCount = 0;
  private drawnNodes = 0;
  private drawnEdges = 0;

  private pointSizeValue = 0.012;
  private pointColorValue = '#8FD0FF';
  private lineColorValue = '#2A5D8F';
  private lineOpacityValue = 0.35;
  private zoomMinValue = 0.15;
  private zoomMaxValue = 12;
  private rotateSensitivityValue = 0.005;
  private coordinateScaleValue = 2.2;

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

    this.nodePositions = new Float32Array(nodeCount * 3);

    const geometry = new THREE.BufferGeometry();
    const attribute = new THREE.BufferAttribute(this.nodePositions, 3);
    attribute.setUsage(THREE.DynamicDrawUsage);
    geometry.setAttribute('position', attribute);
    geometry.setDrawRange(0, 0);

    const material = new THREE.PointsMaterial({
      color: this.pointColorValue,
      size: this.pointSizeValue,
      sizeAttenuation: true,
      transparent: true,
      opacity: 0.95,
    });

    this.points = new THREE.Points(geometry, material);
    this.points.frustumCulled = false;
    this.group.add(this.points);

    this.edgePositions = new Float32Array(edgeCount * 2 * 3);
    const lineGeometry = new THREE.BufferGeometry();
    const lineAttribute = new THREE.BufferAttribute(this.edgePositions, 3);
    lineAttribute.setUsage(THREE.DynamicDrawUsage);
    lineGeometry.setAttribute('position', lineAttribute);
    lineGeometry.setDrawRange(0, 0);

    const lineMaterial = new THREE.LineBasicMaterial({
      color: this.lineColorValue,
      transparent: true,
      opacity: this.lineOpacityValue,
    });

    this.lines = new THREE.LineSegments(lineGeometry, lineMaterial);
    this.lines.frustumCulled = false;
    this.group.add(this.lines);
  }

  addChunk(nodes: StarNode[], edges: StarEdge[]): void {
    if (!this.nodePositions || !this.edgePositions || !this.points || !this.lines) {
      return;
    }

    for (const node of nodes) {
      const offset = node.index * 3;
      if (offset + 2 >= this.nodePositions.length) {
        continue;
      }
      this.nodePositions[offset] = (node.x - 0.5) * this.coordinateScaleValue;
      this.nodePositions[offset + 1] = (node.y - 0.5) * this.coordinateScaleValue;
      this.nodePositions[offset + 2] = (node.z - 0.5) * this.coordinateScaleValue;
    }
    this.drawnNodes = Math.min(this.drawnNodes + nodes.length, this.nodeCount);

    const geometry = this.points.geometry;
    geometry.setDrawRange(0, this.drawnNodes);
    (geometry.getAttribute('position') as THREE.BufferAttribute).needsUpdate = true;

    for (const edge of edges) {
      const offset = this.drawnEdges * 6;
      if (offset + 5 >= this.edgePositions.length) {
        break;
      }

      const child = edge.a * 3;
      const parent = edge.b * 3;
      this.edgePositions[offset] = this.nodePositions[child];
      this.edgePositions[offset + 1] = this.nodePositions[child + 1];
      this.edgePositions[offset + 2] = this.nodePositions[child + 2];
      this.edgePositions[offset + 3] = this.nodePositions[parent];
      this.edgePositions[offset + 4] = this.nodePositions[parent + 1];
      this.edgePositions[offset + 5] = this.nodePositions[parent + 2];
      this.drawnEdges++;
    }

    const lineGeometry = this.lines.geometry;
    lineGeometry.setDrawRange(0, this.drawnEdges * 2);
    (lineGeometry.getAttribute('position') as THREE.BufferAttribute).needsUpdate = true;
  }

  public applyParams(params: ParamsMessage): void {
    this.pointSizeValue = params.pointSize;
    this.pointColorValue = params.pointColor;
    this.lineColorValue = params.lineColor;
    this.lineOpacityValue = params.lineOpacity;
    this.zoomMinValue = params.zoomMin;
    this.zoomMaxValue = params.zoomMax;
    this.rotateSensitivityValue = params.rotateSensitivity;
    this.coordinateScaleValue = params.coordinateScale;

    if (this.points) {
      const material = this.points.material as THREE.PointsMaterial;
      material.size = params.pointSize;
      material.color.set(params.pointColor);
    }

    if (this.lines) {
      const material = this.lines.material as THREE.LineBasicMaterial;
      material.color.set(params.lineColor);
      material.opacity = params.lineOpacity;
    }

    this.camera.position.z = Math.min(
      params.zoomMax,
      Math.max(params.zoomMin, params.cameraZ),
    );
  }

  private readonly animate = (): void => {
    requestAnimationFrame(this.animate);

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
    for (const object of [this.points, this.lines]) {
      if (!object) {
        continue;
      }
      this.group.remove(object);
      object.geometry.dispose();
      (object.material as THREE.Material).dispose();
    }
    this.points = undefined;
    this.lines = undefined;
  }
}
