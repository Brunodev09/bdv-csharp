// numeric strings vs numbers: natural sort, zero-padding, parse-compare, version comparison
const files = ['file10.txt', 'file2.txt', 'file1.txt', 'File3.txt', 'file20.txt', 'file02.txt'];
console.log(files.slice().sort().join(' '));
const natural = (a: string, b: string) => {
  const ra = a.toLowerCase().match(/\d+|\D+/g) ?? [], rb = b.toLowerCase().match(/\d+|\D+/g) ?? [];
  for (let i = 0; i < Math.min(ra.length, rb.length); i++) {
    const x = ra[i], y = rb[i];
    const nx = Number(x), ny = Number(y);
    if (!Number.isNaN(nx) && !Number.isNaN(ny)) { if (nx !== ny) return nx - ny; }
    else if (x !== y) return x < y ? -1 : 1;
  }
  return ra.length - rb.length;
};
console.log(files.slice().sort(natural).join(' '));
const cmpVer = (a: string, b: string) => { const pa = a.split('.').map(Number), pb = b.split('.').map(Number); for (let i = 0; i < Math.max(pa.length, pb.length); i++) { const d = (pa[i] ?? 0) - (pb[i] ?? 0); if (d) return d; } return 0; };
const vers = ['1.10.0', '1.2', '1.2.0', '1.9.9', '0.99', '2', '1.2.10', '1.2.9'];
console.log(vers.slice().sort(cmpVer).join(' '), vers.slice().sort().join(' '));
console.log('10' < '9', 10 < 9, ('10' as any) < 9, Number('10') < Number('9'), ['10', '9', '1'].map(Number).sort((a, b) => a - b).join());
console.log(['1e3', '1000', '0x3E8', '1000.0', ' 1000 '].map(Number).every(n => n === 1000), new Set(['1', '1.0', '01'].map(Number)).size);
