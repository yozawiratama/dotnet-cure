import { useEffect, useState, type FormEvent } from 'react';
// cure.gen.ts is written by the build from the C# endpoints. Run 'cure dev' or 'cure build' once.
import { api, live, type Message } from './cure.gen';

export default function App() {
  const [status, setStatus] = useState('connecting...');
  const [text, setText] = useState('');
  const [sending, setSending] = useState(false);
  const [error, setError] = useState('');
  const [messages, setMessages] = useState<Message[]>([]);

  useEffect(() => {
    api.getGreeting()
      .then((greeting) => setStatus(`${greeting.service} is ${greeting.status}`))
      .catch(() => setStatus('the API did not answer'));
    // The subscription ends when this component goes away.
    return live.messages((message) => setMessages((current) => [message, ...current]));
  }, []);

  async function send(event: FormEvent) {
    event.preventDefault();
    if (!text.trim()) return;
    setSending(true);
    setError('');
    try {
      await api.postMessages({ text });
      setText('');
    } catch {
      setError('The message was not sent.');
    } finally {
      setSending(false);
    }
  }

  return (
    <main>
      <h1>__NAME__</h1>
      <p className="status">{status}</p>

      <form onSubmit={send}>
        <input value={text} onChange={(event) => setText(event.target.value)} maxLength={200} placeholder="Say something" aria-label="Message" />
        <button disabled={sending}>Send</button>
      </form>
      {error && <p className="error">{error}</p>}

      <ul>
        {messages.length === 0 && <li className="empty">Open this page in a second window and send a message.</li>}
        {messages.map((message, index) => (
          <li key={messages.length - index}>{message.text}</li>
        ))}
      </ul>
    </main>
  );
}
