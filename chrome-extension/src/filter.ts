import { JobApplication } from "./types";

export const COMPANY_FILTER_DEBOUNCE_MS = 300;

export interface DebouncedHandler<TArgs extends unknown[]> {
  (...args: TArgs): void;
  cancel(): void;
  flush(): void;
}

/**
 * Delayed handling (debounce) pattern: waits until calls pause for `delayMs`
 * before executing `handler` with the latest arguments.
 */
export function createDebouncedHandler<TArgs extends unknown[]>(
  handler: (...args: TArgs) => void,
  delayMs: number = COMPANY_FILTER_DEBOUNCE_MS
): DebouncedHandler<TArgs> {
  let timerId: ReturnType<typeof setTimeout> | null = null;
  let pendingArgs: TArgs | null = null;

  const cancel = (): void => {
    if (timerId !== null) {
      clearTimeout(timerId);
      timerId = null;
    }
    pendingArgs = null;
  };

  const flush = (): void => {
    if (timerId !== null && pendingArgs !== null) {
      const argsToRun = pendingArgs;
      cancel();
      handler(...argsToRun);
    }
  };

  const debounced = ((...args: TArgs): void => {
    if (timerId !== null) {
      clearTimeout(timerId);
    }
    pendingArgs = args;
    timerId = setTimeout(() => {
      const argsToRun = pendingArgs;
      timerId = null;
      pendingArgs = null;
      if (argsToRun !== null) {
        handler(...argsToRun);
      }
    }, delayMs);
  }) as DebouncedHandler<TArgs>;

  debounced.cancel = cancel;
  debounced.flush = flush;

  return debounced;
}

export function filterApplicationsByCompany(
  applications: JobApplication[],
  query: string
): JobApplication[] {
  const normalizedQuery = query.trim().toLowerCase();
  if (!normalizedQuery) {
    return applications;
  }

  return applications.filter((app) =>
    (app.company ?? "").toLowerCase().includes(normalizedQuery)
  );
}
