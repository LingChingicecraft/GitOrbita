// Bridge smoke test (D16): connects to the host, sends hello, consumes the stream,
// and reports timings/sizes. Usage: node tools/bridge-smoke.mjs <ws-url>
const url = process.argv[2];
if (!url) {
  console.error('usage: node tools/bridge-smoke.mjs <ws-url>');
  process.exit(2);
}

const started = performance.now();
let bytes = 0;
let nodes = 0;
let edges = 0;
let chunks = 0;
let firstChunkMs = 0;
let parseMs = 0;

const socket = new WebSocket(url);

socket.addEventListener('open', () => {
  socket.send(JSON.stringify({ type: 'hello', v: 1 }));
});

socket.addEventListener('message', (event) => {
  const data = typeof event.data === 'string' ? event.data : '';
  bytes += Buffer.byteLength(data);

  const parseStarted = performance.now();
  const message = JSON.parse(data);
  parseMs += performance.now() - parseStarted;

  if (message.type === 'chunk') {
    chunks += 1;
    nodes += message.nodes.length;
    edges += message.edges.length;
    if (firstChunkMs === 0) {
      firstChunkMs = Math.round(performance.now() - started);
    }

    if (message.last) {
      console.log(
        JSON.stringify({
          chunks,
          nodes,
          edges,
          bytes,
          totalMs: Math.round(performance.now() - started),
          firstChunkMs,
          parseMs: Math.round(parseMs),
        }),
      );
      socket.close();
      process.exit(0);
    }
  }
});

socket.addEventListener('error', (event) => {
  console.error('ws error:', event.message ?? event.type);
  process.exit(1);
});

setTimeout(() => {
  console.error('timeout: no final chunk within 30s');
  process.exit(3);
}, 30000);
