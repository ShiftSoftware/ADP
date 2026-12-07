import { joinFields } from './functions';

describe('joinFields', () => {
  const vehicleAndYear = ['vehicle', ' - ', 'year'];

  it('joins filled fields with the separator', () => {
    expect(joinFields(vehicleAndYear, { vehicle: 'Model One', year: '2024' })).toBe('Model One - 2024');
  });

  it('leaves out an empty field and its separator', () => {
    expect(joinFields(vehicleAndYear, { vehicle: 'Model One', year: '' })).toBe('Model One');
    expect(joinFields(vehicleAndYear, { vehicle: 'Model One', year: undefined })).toBe('Model One');
    expect(joinFields(vehicleAndYear, { vehicle: '', year: '2024' })).toBe('2024');
  });
});
