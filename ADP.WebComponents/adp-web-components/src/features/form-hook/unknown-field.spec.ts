import { object, string } from 'yup';

import { FormHook } from './form-hook';

describe('a field name outside the validation schema', () => {
  const createForm = (requiredContext = {}) => new FormHook({ el: document.createElement('div'), structure: { tag: 'div', requiredContext } } as never, object({ name: string() }));

  it('is required only when the structure says so', () => {
    expect(createForm().getInputState('mileage').isRequired).toBe(false);
    expect(createForm({ mileage: true }).getInputState('mileage').isRequired).toBe(true);
  });

  it('has no error when its value changes', () => {
    const form = createForm();
    form.getInputState('mileage');
    form.rerender = jest.fn();

    expect(form.validateForm('mileage', '5000', false)).toEqual({ isError: false, errorMessage: '' });
  });
});
