console.log('config starts');
function fetchConfig(): Promise<{ name: string }> { return new Promise(res => setTimeout(() => res({ name: 'cfg' }), 5)); }
export const config = await fetchConfig();
export const loadedAt = 'after-await';
console.log('config done', config.name);
