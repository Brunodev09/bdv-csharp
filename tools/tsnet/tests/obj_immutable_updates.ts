// immutable state updates (reducer style): nested spreads, array updates by index, toggles, removal
interface Todo { id: number; text: string; done: boolean; tags: string[] }
interface State { todos: Todo[]; filter: 'all' | 'done' | 'open'; meta: { version: number; lastId: number } }
type Action = { t: 'add'; text: string } | { t: 'toggle'; id: number } | { t: 'tag'; id: number; tag: string } | { t: 'remove'; id: number } | { t: 'filter'; f: State['filter'] };
const reduce = (s: State, a: Action): State => {
  switch (a.t) {
    case 'add': { const id = s.meta.lastId + 1; return { ...s, todos: [...s.todos, { id, text: a.text, done: false, tags: [] }], meta: { ...s.meta, lastId: id, version: s.meta.version + 1 } }; }
    case 'toggle': return { ...s, todos: s.todos.map(t => (t.id === a.id ? { ...t, done: !t.done } : t)), meta: { ...s.meta, version: s.meta.version + 1 } };
    case 'tag': return { ...s, todos: s.todos.map(t => (t.id === a.id && !t.tags.includes(a.tag) ? { ...t, tags: [...t.tags, a.tag].sort() } : t)) };
    case 'remove': return { ...s, todos: s.todos.filter(t => t.id !== a.id) };
    case 'filter': return s.filter === a.f ? s : { ...s, filter: a.f };
  }
};
const s0: State = { todos: [], filter: 'all', meta: { version: 0, lastId: 0 } };
const actions: Action[] = [{ t: 'add', text: 'eat' }, { t: 'add', text: 'code' }, { t: 'add', text: 'sleep' }, { t: 'toggle', id: 2 }, { t: 'tag', id: 2, tag: 'work' }, { t: 'tag', id: 2, tag: 'fun' }, { t: 'tag', id: 2, tag: 'work' }, { t: 'remove', id: 1 }, { t: 'filter', f: 'done' }, { t: 'filter', f: 'done' }];
const states = actions.reduce((acc, a) => [...acc, reduce(acc[acc.length - 1], a)], [s0]);
console.log(states.length, states.map(s => s.meta.version).join(), states[0].todos.length, JSON.stringify(states[states.length - 1]));
console.log(states[3].todos[1] === states[4].todos[1], states[4].todos[0] === states[3].todos[0], states[8] === states[9], states[9] === states[10]);
const visible = (s: State) => s.todos.filter(t => s.filter === 'all' || (s.filter === 'done') === t.done).map(t => t.text);
console.log(visible(states[7]).join(), visible(states[10]).join());
