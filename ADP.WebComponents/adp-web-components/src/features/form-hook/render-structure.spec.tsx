import { renderStructure } from './render-structure';

describe('renderStructure', () => {
  it('forwards the shared page clock to mapped form elements', () => {
    const date = jest.fn(() => false);

    renderStructure(
      { name: 'appointmentDate', type: 'date' },
      { date },
      {
        form: {} as never,
        isLoading: false,
        language: 'en',
        locale: {},
        props: { today: '2026-09-01' },
      },
      {},
      -2,
    );

    expect(date).toHaveBeenCalledWith(expect.objectContaining({ props: expect.objectContaining({ name: 'appointmentDate', today: '2026-09-01' }) }));
  });

  it('hides a field only when the structure or the host asks for it', () => {
    const name = jest.fn(() => false);
    const context = () => ({ form: {} as never, isLoading: false, language: 'en' as const, locale: {}, props: {} });
    const hidden = { style: { display: 'none' } };

    renderStructure({ name: 'name', isHidden: true }, { name }, context(), {}, -2);
    renderStructure({ name: 'name' }, { name }, context(), { name: { isHidden: true } }, -2);
    renderStructure('name', { name }, context(), { name: { isHidden: true } }, -2);
    renderStructure({ name: 'name' }, { name }, context(), {}, -2);

    const props = name.mock.calls.map(([call]: any) => call.props);
    expect(props.slice(0, 3)).toEqual([expect.objectContaining(hidden), expect.objectContaining(hidden), expect.objectContaining(hidden)]);
    expect(props[3].style).toBeUndefined();
  });
});
