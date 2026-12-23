// The same server in Node.js with the `ws` package: node node-server.mjs <port>
import { createServer } from 'node:http';
import { WebSocketServer } from 'ws';

const port = Number(process.argv[2] ?? 5303);
const sockets = new WebSocketServer({ noServer: true });
const server = createServer((request, response) => {
  const url = new URL(request.url, 'http://x');
  if (url.pathname === '/bench/memory') return response.end(String(process.memoryUsage().rss));
  if (url.pathname === '/bench/send' && request.method === 'POST') {
    const count = Number(url.searchParams.get('count'));
    for (let i = 0; i < count; i++) {
      const message = JSON.stringify({ number: i, text: 'a message of ordinary length for a list' });
      for (const client of sockets.clients) client.send(message);
    }
    return response.end(String(count));
  }
  response.statusCode = 404;
  response.end();
});
server.on('upgrade', (request, socket, head) => {
  if (new URL(request.url, 'http://x').pathname !== '/live/ticks') return socket.destroy();
  sockets.handleUpgrade(request, socket, head, (ws) => sockets.emit('connection', ws, request));
});
server.listen(port, '127.0.0.1');
