export const versionedTagSuffix = (version: string) => `-v${version.toLowerCase().replace(/[^a-z0-9]/g, '-')}`;
