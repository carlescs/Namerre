import { Injectable, signal } from '@angular/core';

/** Workload limits the server enforces (`Namerre:Limits`), reported by the session endpoint. */
export interface Limits {
  /** Zero means a run takes any number of files. */
  maxFilesPerRun: number;
  maxStepsPerRun: number;
  maxQueuedJobs: number;
}

/** The server's defaults, used until a signed-in session reports the configured values. */
export const defaultLimits: Limits = { maxFilesPerRun: 0, maxStepsPerRun: 32, maxQueuedJobs: 32 };

/** The most files a run takes; `Infinity` when the server sets no limit. */
export function fileLimit(limits: Limits): number {
  return limits.maxFilesPerRun > 0 ? limits.maxFilesPerRun : Number.POSITIVE_INFINITY;
}

@Injectable({ providedIn: 'root' })
export class WorkloadLimits {
  readonly current = signal<Limits>(defaultLimits);
}
