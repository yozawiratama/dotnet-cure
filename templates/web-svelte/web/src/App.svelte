<script lang="ts">
  // cure.gen.ts is written by the build from the C# endpoints. Run 'cure dev' or 'cure build' once.
  import { api, live, type Message } from './cure.gen';

  let status = $state('connecting...');
  let text = $state('');
  let sending = $state(false);
  let error = $state('');
  let messages = $state<Message[]>([]);

  api.getGreeting()
    .then((greeting) => (status = `${greeting.service} is ${greeting.status}`))
    .catch(() => (status = 'the API did not answer'));

  // The subscription ends when this component goes away.
  $effect(() => live.messages((message) => messages.unshift(message)));

  async function send(event: SubmitEvent) {
    event.preventDefault();
    if (!text.trim()) return;
    sending = true;
    error = '';
    try {
      await api.postMessages({ text });
      text = '';
    } catch {
      error = 'The message was not sent.';
    } finally {
      sending = false;
    }
  }
</script>

<main>
  <h1>__NAME__</h1>
  <p class="status">{status}</p>

  <form onsubmit={send}>
    <input bind:value={text} maxlength="200" placeholder="Say something" aria-label="Message" />
    <button disabled={sending}>Send</button>
  </form>
  {#if error}<p class="error">{error}</p>{/if}

  <ul>
    {#each messages as message}
      <li>{message.text}</li>
    {:else}
      <li class="empty">Open this page in a second window and send a message.</li>
    {/each}
  </ul>
</main>
