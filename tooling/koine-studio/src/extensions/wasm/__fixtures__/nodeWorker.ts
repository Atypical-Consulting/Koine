// Runs analyzer.worker.ts on a real Node worker_thread behind the browser Worker's message interface,
// so loader tests exercise the actual worker script, a real thread and a real terminate() (#2047).
// happy-dom has no Worker; Node type-strips the import-free worker file itself.

import { Worker } from 'node:worker_threads';
import type { WorkerLike } from '@/host/browser/workerClient';

const workerUrl = new URL('../analyzer.worker.ts', import.meta.url).href;

// Gives the worker script the `self.onmessage` / `self.postMessage` globals a browser Worker has.
const shim = `
import { parentPort } from 'node:worker_threads';
globalThis.self = globalThis;
globalThis.postMessage = (m) => parentPort.postMessage(m);
parentPort.on('message', (data) => globalThis.onmessage?.({ data }));
await import(${JSON.stringify(workerUrl)});
`;

export interface SpawnLog {
  spawned: number;
}

export function nodeWorkerSpawner(log: SpawnLog = { spawned: 0 }): () => WorkerLike {
  return () => {
    log.spawned++;
    const thread = new Worker(new URL(`data:text/javascript,${encodeURIComponent(shim)}`));
    const like: WorkerLike = {
      onmessage: null,
      onerror: null,
      postMessage: (msg) => thread.postMessage(msg),
      terminate: () => void thread.terminate()
    };
    thread.on('message', (data: unknown) => like.onmessage?.({ data }));
    thread.on('error', (err: Error) => like.onerror?.({ message: err.message }));
    return like;
  };
}
