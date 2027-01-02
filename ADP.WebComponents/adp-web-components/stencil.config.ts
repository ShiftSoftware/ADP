import { Config } from '@stencil/core';
import alias from '@rollup/plugin-alias';
// @ts-ignore
import path from 'path';
// @ts-ignore
import fs from 'fs';
import { sass } from '@stencil/sass';
import tailwind, { tailwindHMR, setPluginConfigurationDefaults } from 'stencil-tailwind-plugin';
import tailwindcss from 'tailwindcss';
import tailwindConf from './tailwind.config';
import autoprefixer from 'autoprefixer';
import { versionedTagSuffix } from './src/global/lib/tag-suffix';

// A styleUrl file whose first line is `/* tailwind: off */` is built without Tailwind's preflight;
// it imports src/components/style/base.css instead.
const PLAIN_CSS_MARKER = /^\s*\/\*\s*tailwind:\s*off\b/;

function isPlainCss(file: string): boolean {
  if (!/\.css$/i.test(file)) return false;
  try {
    return PLAIN_CSS_MARKER.test(fs.readFileSync(file, 'utf8'));
  } catch {
    return false;
  }
}

const componentTags = (fs.readdirSync('src/components', { recursive: true }) as string[])
  .filter(file => file.endsWith('.tsx'))
  .flatMap(file => [...fs.readFileSync(path.join('src/components', file), 'utf8').matchAll(/\btag:\s*'([a-z0-9-]+)'/g)].map(match => match[1]));
const tagSuffix = versionedTagSuffix(JSON.parse(fs.readFileSync('package.json', 'utf8')).version);
const tagInSelector = () => new RegExp(`(?<![\\w.#="'-])(${componentTags.join('|')})(?![\\w-])`, 'g');

// A tag that src/global/lib/tag-isolation.ts renamed at runtime must still match the CSS written for its plain name.
const versionedTagSelectors = {
  postcssPlugin: 'versioned-tag-selectors',
  Rule(rule: any) {
    if (rule.selector.includes(tagSuffix)) return;
    const renamed = rule.selectors.filter((selector: string) => tagInSelector().test(selector)).map((selector: string) => selector.replace(tagInSelector(), `$1${tagSuffix}`));
    if (renamed.length) rule.selectors = [...rule.selectors, ...renamed];
  },
};

setPluginConfigurationDefaults({
  tailwindConf: (filename: string, { content, corePlugins }: any) => ({
    ...tailwindConf,
    content,
    corePlugins: { ...corePlugins, preflight: isPlainCss(filename) ? false : corePlugins.preflight },
  }),
  postcss: {
    plugins: [tailwindcss(), autoprefixer(), versionedTagSelectors],
  },
});

export const config: Config = {
  devMode: false,
  minifyJs: true,
  minifyCss: true,
  sourceMap: false,
  globalScript: 'src/global/lib/middleware.ts',
  namespace: 'shift-components',
  plugins: [
    sass(),
    tailwind(),
    tailwindHMR(),
    alias({
      entries: [
        { find: '~lib', replacement: path.resolve('src/global/lib') },
        { find: '~locales', replacement: path.resolve('src/locales') },
        { find: '~features', replacement: path.resolve('src/features') },
        { find: '~types', replacement: path.resolve('src/global/types') },
        { find: '~assets', replacement: path.resolve('src/global/assets') },
      ],
    }),
  ],
  preamble: 'Built by ShiftSoftware\nCopyright (c)',
  outputTargets: [
    {
      type: 'dist',
      polyfills: true,
      esmLoaderPath: '../loader',
    },
    {
      minify: true,
      externalRuntime: false,
      type: 'dist-custom-elements',
      copy: [
        { src: 'locales', dest: 'dist/locales' },
        { src: 'features/mocks/data/assets', dest: 'dist/mocks/assets' },
        { src: 'integration/integration-manifest.json', dest: 'dist/integration-manifest.json' },
        { src: 'integration/host-loader.js', dest: 'dist/host-loader.js' },
        { src: 'integration/host-loader.d.ts', dest: 'dist/host-loader.d.ts' },
        { src: 'templates/production-host', dest: 'dist/templates/production-host' },
      ],
      customElementsExportBehavior: 'auto-define-custom-elements',
    },
    {
      type: 'docs-json',
      file: 'dist/stencil-docs.json',
    },
    {
      type: 'www',
      serviceWorker: null,
      copy: [
        { src: 'index.html' },
        { src: 'architecture.html', dest: 'architecture.html' },
        { src: '404.html', dest: '404.html' },
        { src: 'templates' },
        { src: 'locales', dest: 'locales' },
        { src: 'features/mocks/data', dest: 'mocks' },
      ],
    },
  ],
  devServer: {
    port: 3000,
    reloadStrategy: 'pageReload',
  },
  testing: {
    // Spec tests render components that import status icons as modules. Jest has no loader for a
    // binary asset, so it resolves them to a stub — a spec asserts which icon slot is filled, never
    // what the file contains.
    moduleNameMapper: {
      '\.(svg|png|jpg|jpeg|gif|webp)$': '<rootDir>/src/tests/asset-stub.js',
    },
  },
};
