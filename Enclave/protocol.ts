export interface StarNode {
  sha: string;
  index: number;
  x: number;
  y: number;
  z: number;
  colorKey: number;
  size: number;
  parentCount: number;
  message: string;
  authorName: string;
  authorEmail: string;
  authorTime: string;
  commitTime: string;
  fileCount: number;
  additions: number;
  deletions: number;
}

export interface StarEdge {
  a: number;
  b: number;
  kind?: number;
}

export interface SchemaMessage {
  v: number;
  type: 'schema';
  schemaVersion: number;
  fields: string[];
}

export interface ParamsMessage {
  v: number;
  type: 'params';
  pointSize: number;
  mainPointSize: number;
  forkPointSize: number;
  pointColor: string;
  mainPointColor: string;
  branchPalette: string[];
  lineColor: string;
  lineOpacity: number;
  mergeLineColor: string;
  mergeLineOpacity: number;
  cameraZ: number;
  zoomMin: number;
  zoomMax: number;
  rotateSensitivity: number;
  coordinateScale: number;
  glowRadius: number;
  trailLength: number;
  cardsEnabled: boolean;
  cardDistance: number;
}

export interface SnapshotMessage {
  v: number;
  type: 'snapshot';
  repoId: string;
  totalNodes: number;
  totalEdges: number;
}

export interface ChunkMessage {
  v: number;
  type: 'chunk';
  repoId: string;
  chunkId: number;
  last: boolean;
  nodes: StarNode[];
  edges: StarEdge[];
}

export type ServerMessage = SchemaMessage | ParamsMessage | SnapshotMessage | ChunkMessage;
