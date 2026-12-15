// The subset of vite/client's module declarations this fixture uses.
declare module '*?raw' { const text: string; export default text; }
declare module '*?url' { const url: string; export default url; }
declare module '*.svg' { const url: string; export default url; }
declare module '*.png' { const url: string; export default url; }
interface ImportMetaEnv { readonly MODE: string; readonly DEV: boolean; readonly PROD: boolean; readonly BASE_URL: string; }
interface ImportMeta { readonly env: ImportMetaEnv; glob<T = unknown>(pattern: string, options?: { eager?: boolean }): Record<string, T>; }
