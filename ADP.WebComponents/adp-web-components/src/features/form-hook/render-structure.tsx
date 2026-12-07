import { h, JSX } from '@stencil/core';
import { FormElementStructure, FormElementMapper, FormElementMapperFunctionProps } from '~features/form-hook';
import cn from '~lib/cn';

export function renderStructure(
  structure: FormElementStructure<any> | string,
  elementMapper: FormElementMapper<any, any>,
  generaProps: FormElementMapperFunctionProps<any>,
  fields: object,
  currentStep: number,
): JSX.Element | false {
  // @ts-ignore
  if (currentStep !== -2 || structure?.step !== undefined) {
    if (currentStep === -1) {
      // @ts-ignore
      if (structure?.step !== undefined && structure?.step !== -1) return false;
      // @ts-ignore
    } else if (!!structure?.step && structure?.step !== currentStep) return false;
  }

  if (typeof structure === 'string') {
    if (typeof structure === 'string' && structure && elementMapper[structure]) {
      generaProps.props['name'] = structure;
      generaProps.props = applyHidden({ ...generaProps.props, ...(fields && fields[structure] ? fields[structure] : {}) });

      return elementMapper[structure]({ ...generaProps, ...(fields && fields[structure] ? fields[structure] : {}) });
    }
  } else {
    const { tag, name, children, data, type, ...props } = structure;

    if (tag) {
      const Tag = tag as any;

      return (
        <Tag {...props} part={cn(props?.id, props?.class, `element-${tag}`, tag)}>
          {Array.isArray(children) && children.map(child => renderStructure(child, elementMapper, { ...generaProps }, fields, currentStep))}

          {typeof children === 'object' && !Array.isArray(children) && children !== null && children?.[generaProps?.language]}
        </Tag>
      );
    }

    const newProps = {
      ...generaProps,
      props: applyHidden({
        today: generaProps.props.today,
        ...structureAppearance(generaProps.props),
        ...props,
        ...(fields && fields[name] ? fields[name] : {}),
        name,
        wrapperId: props?.id,
        form: generaProps.form,
        wrapperClass: props?.class,
        isLoading: generaProps.isLoading,
      }),
    };

    if (((typeof name === 'string' && name) || (typeof type === 'string' && type)) && elementMapper[type || name]) return elementMapper[type || name](newProps);
  }

  return false;
}

const applyHidden = (props: Record<string, any>) => (props.isHidden ? { ...props, style: { ...props.style, display: 'none' } } : props);

// Only keys the structure actually sets, so a structure without them renders the same DOM as before.
export function structureAppearance(data?: Record<string, unknown>): Partial<Record<'appearance' | 'colorScheme' | 'size', string>> {
  const shared: Partial<Record<'appearance' | 'colorScheme' | 'size', string>> = {};

  if (typeof data?.appearance === 'string' && data.appearance) shared.appearance = data.appearance;
  if (typeof data?.colorScheme === 'string' && data.colorScheme) shared.colorScheme = data.colorScheme;
  if (typeof data?.size === 'string' && data.size) shared.size = data.size;

  return shared;
}
