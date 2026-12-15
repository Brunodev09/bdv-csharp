// node --import ./ts_register.mjs …: lets node (type stripping) import Vite-style extensionless .ts modules.
import { register } from 'node:module';
register('./ts_hooks.mjs', import.meta.url);
