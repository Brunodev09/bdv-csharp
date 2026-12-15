export const NAME = 'view';
export default async function (n: number) { await Promise.resolve(); return `${NAME}:${n * 2}`; }
