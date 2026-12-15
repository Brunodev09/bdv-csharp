// JSON.parse of nested structures; printing parsed values with console.log and JSON.stringify
const texts = ['{"a":1,"b":[true,false,null],"c":{"d":"e"}}', '[1, 2.5, -3e2, 0.1, 1e21, -0]', '"str\\u00e9\\n"', '42', 'null', 'true', ' [ ] ', '{}', '{"nested":{"deep":{"deeper":[[[1]]]}}}', '{"dup":1,"dup":2}', '{"1":"one","b":"bee","0":"zero"}'];
for (const t of texts) {
  const v = JSON.parse(t);
  console.log(typeof v, Array.isArray(v), JSON.stringify(v));
  console.log(v);
}
const bad = ['{a:1}', "{'a':1}", '[1,]', '', 'undefined', '01', 'NaN', '{"a":1}x', '"\t"'];
for (const t of bad) { try { JSON.parse(t); console.log('parsed?!', t); } catch (e) { console.log('error', (e as Error).name, JSON.stringify(t)); } }
const revived = JSON.parse('{"a":1,"b":{"c":2,"d":[3,4]}}', (k, v) => (typeof v === 'number' ? v * 100 : v));
console.log(JSON.stringify(revived));
const keys: string[] = [];
JSON.parse('{"x":{"y":1},"z":[5]}', function (k, v) { keys.push(k === '' ? '<root>' : k); return v; });
console.log(keys.join(','));
console.log(JSON.parse('1E3'), JSON.parse('-0.0'), Object.is(JSON.parse('-0'), -0), JSON.parse('"\\ud83d\\ude00"'), JSON.parse('123456789012345678901234567890'));
