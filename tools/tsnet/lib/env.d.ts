// Host globals available to tsnet programs when the project has no DOM/node typings (the C# runtime implements them).
interface Console {
  log(...data: any[]): void; error(...data: any[]): void; warn(...data: any[]): void; info(...data: any[]): void; debug(...data: any[]): void; trace(...data: any[]): void;
  // (graceful built-ins, docs/TSNET.md §12: approximated at run time, each call site reported as a gap)
  assert(condition?: boolean, ...data: any[]): void; count(label?: string): void; countReset(label?: string): void; dir(item?: any, options?: any): void;
  table(tabularData?: any, properties?: string[]): void; group(...data: any[]): void; groupCollapsed(...data: any[]): void; groupEnd(): void;
  time(label?: string): void; timeEnd(label?: string): void; timeLog(label?: string, ...data: any[]): void;
}
declare var console: Console;
declare function setTimeout<A extends any[]>(handler: (...args: A) => void, timeout?: number, ...args: A): number;
declare function setInterval<A extends any[]>(handler: (...args: A) => void, timeout?: number, ...args: A): number;
declare function clearTimeout(id: number | undefined): void;
declare function clearInterval(id: number | undefined): void;
declare function requestAnimationFrame(callback: (time: number) => void): number;
declare function cancelAnimationFrame(handle: number): void;
declare function queueMicrotask(callback: () => void): void;
declare function structuredClone<T>(value: T): T;
interface Performance { now(): number; }
declare var performance: Performance;
declare function btoa(data: string): string;
declare function atob(data: string): string;
