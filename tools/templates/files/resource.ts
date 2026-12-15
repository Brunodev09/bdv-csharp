import { Resource, Export, int } from 'bdv';

/** TODO: what this data describes. One .res.json file per variant: { "type": "__CLASS__", … }. */
export class __CLASS__ extends Resource {
  @Export({ Min: 0, Max: 100 }) Value: int = 1;
  @Export Label = '';
}
