// enums in switch statements, exhaustive handling, state machines over enums
enum State { Idle, Walking, Running, Jumping, Dead }
enum Input { None = 'none', Move = 'move', Sprint = 'sprint', Jump = 'jump', Hit = 'hit' }
function step(s: State, i: Input): State {
  switch (s) {
    case State.Dead: return s;
    case State.Jumping: return i === Input.Hit ? State.Dead : State.Idle;
    default:
      switch (i) {
        case Input.Move: return State.Walking;
        case Input.Sprint: return s === State.Walking || s === State.Running ? State.Running : State.Walking;
        case Input.Jump: return State.Jumping;
        case Input.Hit: return State.Dead;
        case Input.None: return State.Idle;
      }
  }
}
let s = State.Idle;
const inputs = [Input.Move, Input.Sprint, Input.Sprint, Input.Jump, Input.None, Input.Sprint, Input.Jump, Input.Hit, Input.Move];
const trace: string[] = [];
for (const i of inputs) { s = step(s, i); trace.push(State[s]); }
console.log(trace.join(' > '));
function speed(st: State): number {
  switch (st) { case State.Idle: case State.Dead: return 0; case State.Walking: return 1.5; case State.Running: return 4; case State.Jumping: return 2; }
}
console.log([State.Idle, State.Walking, State.Running, State.Jumping, State.Dead].map(speed).join());
const label = (i: Input) => { switch (i) { case Input.Jump: case Input.Hit: return 'action'; default: return 'move:' + i; } };
console.log(Object.values(Input).map(label).join(' '));
const counts = new Map<State, number>();
for (const t of trace) { const st = State[t as keyof typeof State]; counts.set(st, (counts.get(st) ?? 0) + 1); }
console.log([...counts].map(([k, v]) => `${State[k]}=${v}`).join(' '));
