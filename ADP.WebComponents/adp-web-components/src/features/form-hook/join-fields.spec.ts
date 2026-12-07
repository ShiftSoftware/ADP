import { joinFields } from './functions';

describe('joinFields', () => {
  it.each([
    [{ vehicle: 'Model One', year: '2024' }, 'Model One - 2024'],
    [{ vehicle: 'Model One', year: '' }, 'Model One'],
    [{ vehicle: 'Model One', year: undefined }, 'Model One'],
    [{ vehicle: '', year: '2024' }, '2024'],
    [{ vehicle: '', year: '' }, ''],
  ])('joins %j as "%s"', (payload, expected) => {
    expect(joinFields(['vehicle', ' - ', 'year'], payload)).toBe(expected);
  });

  it('keeps one separator around an empty middle field, and literal text', () => {
    expect(joinFields(['a', ' ', 'b', ' ', 'c'], { a: 'A', b: '', c: 'C' })).toBe('A C');
    expect(joinFields(['Ref ', 'a', '.'], { a: 'A' })).toBe('Ref A.');
  });
});
