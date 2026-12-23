// The load: N subscribers, then the server is asked to send M messages to all of them.
// node client.mjs <raw|signalr> <port> <subscribers> <messages>
// One client for all three servers, so the client side costs the same in every run.
const [protocol, port, n, m] = [process.argv[2], process.argv[3], Number(process.argv[4]), Number(process.argv[5])];
const base = `http://127.0.0.1:${port}`;
const RS = '\x1e'; // SignalR's JSON protocol ends every frame with this character
const memory = async () => Number(await (await fetch(base + '/bench/memory')).text()) / (1024 * 1024);

let received = 0;
let first = 0;
let last = 0;
let done;
const all = new Promise((resolve) => (done = resolve));
const count = (k) => {
  if (received === 0) first = performance.now();
  received += k;
  if (received >= n * m) {
    last = performance.now();
    done();
  }
};

const connect = () => new Promise((resolve, reject) => {
  const socket = new WebSocket(`ws://127.0.0.1:${port}/live/ticks`);
  socket.onerror = () => reject(new Error('connection failed'));
  if (protocol === 'raw') {
    socket.onopen = () => resolve(socket);
    socket.onmessage = () => count(1);
    return;
  }
  let ready = false;
  socket.onopen = () => socket.send('{"protocol":"json","version":1}' + RS);
  socket.onmessage = (event) => {
    let k = 0;
    for (const frame of String(event.data).split(RS)) {
      if (!frame) continue;
      if (!ready) { ready = true; resolve(socket); continue; } // the handshake answer: {}
      if (JSON.parse(frame).type === 1) k++;                    // an invocation; pings are type 6
    }
    if (k) count(k);
  };
});

const before = await memory();
const started = performance.now();
const sockets = [];
for (let i = 0; i < n; i += 100) sockets.push(...(await Promise.all(Array.from({ length: Math.min(100, n - i) }, connect))));
const connectMs = performance.now() - started;
await new Promise((r) => setTimeout(r, 1500));
const idle = await memory();

const sendStarted = performance.now();
await fetch(`${base}/bench/send?count=${m}`, { method: 'POST' });
const timeout = setTimeout(() => { console.error(`timeout: ${received}/${n * m} received`); process.exit(1); }, 60_000);
await all;
clearTimeout(timeout);
const after = await memory();

console.log(JSON.stringify({
  subscribers: n, messages: m, deliveries: received,
  connectMs: Math.round(connectMs),
  deliverMs: Math.round(last - sendStarted),
  perSecond: Math.round(received / ((last - sendStarted) / 1000)),
  memoryStartMb: Math.round(before), memoryIdleMb: Math.round(idle), memoryAfterMb: Math.round(after),
  perSubscriberKb: Math.round(((idle - before) * 1024) / n),
}));
for (const socket of sockets) socket.close();
process.exit(0);
