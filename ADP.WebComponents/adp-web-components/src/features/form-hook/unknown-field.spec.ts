import { object, string } from 'yup';

import { FormHook } from './form-hook';

describe('a field name outside the validation schema', () => {
  const createForm = ({ node = {}, requiredContext = {}, element = {} } = {}) => {
    const formSubmit = jest.fn();
    const structure = { tag: 'div', requiredContext, children: [{ name: 'mileage', type: 'name', ...node }] };
    const form = new FormHook({ el: document.createElement('div'), structure, formSubmit } as never, object({ name: string() }));

    form.rerender = jest.fn();
    form.subscribe('mileage', { reset: () => {}, ...element });

    return { form, formSubmit, field: form.getInputState('mileage') };
  };

  const submit = async (form: FormHook<any>) => {
    form.submit();
    await new Promise(resolve => setTimeout(resolve));
  };

  it('is optional by default', async () => {
    const { form, formSubmit, field } = createForm();
    await submit(form);

    expect(field.isRequired).toBe(false);
    expect(form.validateForm('mileage', '', false)).toEqual({ isError: false, errorMessage: '' });
    expect(formSubmit).toHaveBeenCalled();
  });

  it.each([{ requiredContext: { mileage: true } }, { node: { isRequired: true } }])('blocks an empty submit when marked required: %j', async options => {
    const { form, formSubmit, field } = createForm(options);
    await submit(form);

    expect(field).toMatchObject({ isRequired: true, isError: true, errorMessage: 'mileage-require' });
    expect(formSubmit).not.toHaveBeenCalled();
    expect(form.validateForm('mileage', '5000', false)).toEqual({ isError: false, errorMessage: '' });
  });

  it('reads the value of a field without a named input', async () => {
    const { form, formSubmit, field } = createForm({ node: { isRequired: true }, element: { getValue: () => '2030-01-01T09:00' } });
    await submit(form);

    expect(field.isRequired).toBe(true);
    expect(formSubmit).toHaveBeenCalled();
  });

  it('checks minLength and pattern from the structure only when a value is given', () => {
    const { form } = createForm({ node: { minLength: 5, pattern: '^[a-z]+$' } });

    expect(form.validateForm('mileage', '', false)).toEqual({ isError: false, errorMessage: '' });
    expect(form.validateForm('mileage', 'abc', false)).toEqual({ isError: true, errorMessage: 'mileage-format' });
    expect(form.validateForm('mileage', 'ABCDEF', false)).toEqual({ isError: true, errorMessage: 'mileage-format' });
    expect(form.validateForm('mileage', 'abcdef', false)).toEqual({ isError: false, errorMessage: '' });
  });

  it('checks a field on leaving it only when the structure asks for it', () => {
    const leave = (data: object) => {
      const el = document.createElement('div');
      const input = document.createElement('input');
      el.append(input);

      const structure = { tag: 'div', data, children: [{ name: 'mileage', type: 'name', isRequired: true }] };
      const form = new FormHook({ el: document.createElement('div'), structure, formSubmit: jest.fn() } as never, object({ name: string() }));
      form.rerender = jest.fn();
      form.subscribe('mileage', { reset: () => {}, el } as never);
      const field = form.getInputState('mileage');
      form.onFocusOut({ target: input, relatedTarget: null } as never);

      return field;
    };

    expect(leave({})).toMatchObject({ isError: false });
    expect(leave({ validateOnBlur: true })).toMatchObject({ isError: true, errorMessage: 'mileage-require' });
  });
});
