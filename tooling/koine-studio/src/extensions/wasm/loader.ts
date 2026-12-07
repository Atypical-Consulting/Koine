// Loads an analyzer extension shipped as a core wasm module (#2047, ADR 0025). The module is compiled
// and its imports checked against the koine:host ABI on the main thread (compiling runs no guest
// code); only then is a dedicated Worker spawned to instantiate and run it. Every round trip to the
// Worker carries a deadline: when it passes, the Worker is terminated and the call rejects with
// ExtensionTimeoutError. A terminated handle stays dead; load the module again for a fresh guest.

import type { WorkerLike } from '@/host/browser/workerClient';
import { checkImports } from './abi';

export class ExtensionTimeoutError extends Error {
  constructor(readonly deadlineMs: number) {
    super(`extension did not answer within ${deadlineMs} ms and was terminated`);
    this.name = 'ExtensionTimeoutError';
  }
}

/** The guest failed (a trap, a missing export) or its Worker died; the message says how. */
export class ExtensionFailedError extends Error {
  constructor(message: string) {
    super(message);
    this.name = 'ExtensionFailedError';
  }
}

export interface AnalyzerHandle {
  /** Runs the guest over a model view (see abi.ts) and resolves its diagnostic lines. */
  analyze(view: string): Promise<string>;
  /** Terminates the Worker. Idempotent. */
  dispose(): void;
}

export interface LoadAnalyzerOptions {
  /** Per-call budget, including instantiation (a module's start function runs then). */
  deadlineMs: number;
  /** Receives the guest's `koine:host/log` messages. */
  onLog?: (message: string) => void;
  /** Worker factory; tests run the same worker script on a Node worker_thread through it. */
  spawn?: () => WorkerLike;
}

function spawnModuleWorker(): WorkerLike {
  // Literal `new Worker(new URL(...), { type: 'module' })` so Vite bundles the worker script.
  return new Worker(new URL('./analyzer.worker.ts', import.meta.url), { type: 'module' }) as unknown as WorkerLike;
}

type Reply = { type: 'ready' } | { type: 'result'; output: string } | { type: 'log'; message: string } | { type: 'error'; message: string };

export async function loadAnalyzer(bytes: Uint8Array<ArrayBuffer>, opts: LoadAnalyzerOptions): Promise<AnalyzerHandle> {
  const module = await WebAssembly.compile(bytes);
  checkImports(module);

  const worker = (opts.spawn ?? spawnModuleWorker)();
  let dead = false;
  let pending: { resolve(output: string): void; reject(err: Error): void; timer: ReturnType<typeof setTimeout> } | undefined;

  const settle = (outcome: string | Error): void => {
    const call = pending;
    if (!call) return;
    pending = undefined;
    clearTimeout(call.timer);
    if (typeof outcome === 'string') call.resolve(outcome);
    else call.reject(outcome);
  };
  // Terminating mid-call settles that call now, rather than leaving it to time out later.
  const dispose = (): void => {
    if (dead) return;
    dead = true;
    worker.terminate();
    settle(new ExtensionFailedError('extension was terminated'));
  };

  worker.onmessage = ({ data }) => {
    const reply = data as Reply;
    if (reply.type === 'log') opts.onLog?.(reply.message);
    else if (reply.type === 'error') settle(new ExtensionFailedError(reply.message));
    else settle(reply.type === 'result' ? reply.output : '');
  };
  worker.onerror = (ev) => {
    settle(new ExtensionFailedError(ev.message ?? 'extension worker failed'));
    dispose();
  };

  // One call in flight at a time; `analyze` queues behind the previous call.
  const roundTrip = (msg: unknown): Promise<string> =>
    new Promise((resolve, reject) => {
      if (dead) return reject(new ExtensionFailedError('extension was terminated'));
      const timer = setTimeout(() => {
        settle(new ExtensionTimeoutError(opts.deadlineMs));
        dispose();
      }, opts.deadlineMs);
      pending = { resolve, reject, timer };
      worker.postMessage(msg);
    });

  try {
    await roundTrip({ type: 'init', module });
  } catch (err) {
    dispose();
    throw err;
  }

  let queue: Promise<unknown> = Promise.resolve();
  return {
    analyze(view) {
      const result = queue.then(() => roundTrip({ type: 'analyze', view }));
      queue = result.catch(() => undefined);
      return result;
    },
    dispose
  };
}
