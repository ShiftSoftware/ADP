import { setTagTransformer } from '@stencil/core';

import { version } from '../../../package.json';
import { versionedTagSuffix } from './tag-suffix';

const ownersKey = Symbol.for('shiftsoftware.adp-web-components.tag-owners');
const suffix = versionedTagSuffix(version);

// A tag can be registered once per document: when another version already holds one, this
// version registers and renders its own copy under a versioned name instead of reusing it.
export function isolateTagsFromOtherVersions(): void {
  if (typeof customElements === 'undefined') return;

  const owners: Record<string, string> = ((globalThis as any)[ownersKey] ??= {});
  const chosen = new Map<string, string>();

  setTagTransformer(tag => {
    if (!tag.includes('-')) return tag;

    let name = chosen.get(tag);
    if (name === undefined) {
      const free = owners[tag] === version || (!owners[tag] && !customElements.get(tag));
      name = free ? tag : tag + suffix;
      owners[name] ??= version;
      chosen.set(tag, name);
    }
    return name;
  });
}
