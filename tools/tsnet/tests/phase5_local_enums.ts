// enums declared inside functions (and methods): constant members, computed members evaluated when the function runs
function classify(n: number) {
  enum Size { Small = 1, Medium, Large = 10 }
  const label = n < Size.Medium ? Size[Size.Small] : n < Size.Large ? 'Medium' : 'Large';
  return `${label}:${Size.Large}`;
}
console.log(classify(0), classify(5), classify(50));
class Machine {
  run(k: number) {
    enum State { Idle = 'idle', Busy = 'busy' }
    enum Scaled { Base = 'abc'.length, Double = Base * 2 }
    return [k > 0 ? State.Busy : State.Idle, Scaled.Double, Object.keys(State).join()].join(' ');
  }
}
console.log(new Machine().run(1), new Machine().run(0));
const f = () => { enum Dir { Up, Down } return Dir[1] + Dir.Up; };
console.log(f());
