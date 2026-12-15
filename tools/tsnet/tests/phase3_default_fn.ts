// tsnet phase 3: an anonymous `export default function (…) {}` — imported by name and through a namespace object
import view from './phase3_default_fn/view';
import * as ns from './phase3_default_fn/view';
view(3).then(r => console.log(r));
const f = ns.default;
f(5).then(r => console.log(r, typeof ns.default, ns.NAME));
