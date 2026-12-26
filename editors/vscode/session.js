// One long-lived `cure editor` process per project. It is kept because the first answer has to load
// every reference and the next ones do not; it ends by itself after ten quiet minutes.
const { spawn } = require('child_process');
const readline = require('readline');

const IDLE_MS = 10 * 60 * 1000;

class CureSession {
  /// options: { exe, project, cwd, env, onAnswer(answer), onProblem(kind, detail), idleMs }
  constructor(options) {
    this.options = options;
    this.child = undefined;
    this.waiting = false; // an answer is on its way
    this.again = false;   // something changed after that request was sent
    this.number = 0;
  }

  /// Asks for a refresh. Many calls while one runs give one more run, not many.
  refresh() {
    if (this.disposed) return;
    if (this.waiting) { this.again = true; return; }
    this.waiting = true;
    clearTimeout(this.idle);
    const child = this.child ?? this.start();
    if (child.stdin.writable) child.stdin.write(`${++this.number}\n`);
  }

  start() {
    const { exe, project, cwd, env } = this.options;
    // No shell: the path of the project is an argument, never part of a command line.
    const child = this.child = spawn(exe, ['editor', '--project', project], { cwd, env: { ...process.env, ...env }, windowsHide: true, stdio: ['pipe', 'pipe', 'pipe'] });
    let errors = '';
    child.stderr.on('data', d => { errors = (errors + d).slice(-2000); });
    child.stdin.on('error', () => {}); // the exit below says why
    readline.createInterface({ input: child.stdout }).on('line', line => {
      if (this.child !== child) return;
      let answer;
      try { answer = JSON.parse(line); } catch { return; }
      this.waiting = false;
      this.idle = setTimeout(() => this.stop(), this.options.idleMs ?? IDLE_MS);
      this.idle.unref?.();
      this.options.onAnswer(answer);
      if (this.again) { this.again = false; this.refresh(); }
    });
    const ended = (kind, detail) => {
      if (this.child !== child) return;
      this.child = undefined;
      this.waiting = this.again = false;
      clearTimeout(this.idle);
      if (!this.disposed) this.options.onProblem(kind, detail);
    };
    child.on('error', e => ended(e.code === 'ENOENT' ? 'missing' : 'failed', e.message));
    // Code 2 is wrong usage: a cure from before this command existed.
    child.on('close', code => ended(code === 2 ? 'old' : 'failed', errors.trim() || `exit code ${code}`));
    return child;
  }

  /// Closing its input is how the process is asked to end; it is also what happens when VS Code itself ends.
  stop() {
    const child = this.child;
    this.child = undefined;
    this.waiting = this.again = false;
    clearTimeout(this.idle);
    child?.stdin.end();
  }

  dispose() { this.disposed = true; this.stop(); }
}

module.exports = { CureSession };
