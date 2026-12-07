import { joinFields } from './functions';

describe('joinFields', () => {
  it.each([
    [['a', ' - ', 'b'], { a: 'A', b: 'B' }, 'A - B'],
    [['a', ' - ', 'b'], { a: 'A', b: '' }, 'A'],
    [['a', ' - ', 'b'], { a: 'A', b: undefined }, 'A'],
    [['a', ' - ', 'b'], { a: '', b: 'B' }, 'B'],
    [['a', ' - ', 'b'], { a: '', b: '' }, ''],
    [['a', ' ', 'b', ' ', 'c'], { a: 'A', b: '', c: 'C' }, 'A C'],
    [['Ref ', 'a', '.'], { a: 'A' }, 'Ref A.'],
  ])('joins %j of %j as "%s"', (parts, payload, expected) => {
    expect(joinFields(parts, payload)).toBe(expected);
  });
});
