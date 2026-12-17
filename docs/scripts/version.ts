import { readFileSync } from 'node:fs';

// CI supplies the tag being tested or the latest stable release. Local previews work offline.
const version = process.env.SHARPITE_DOCS_PREVIEW || process.env.SHARPITE_DOCS_VERSION ||
  readFileSync('../Directory.Build.props', 'utf8').match(/<VersionPrefix>([^<]+)<\/VersionPrefix>/)?.[1];
if (!version || !/^\d+\.\d+\.\d+(?:-[\w.-]+)?$/.test(version)) throw new Error('Invalid Sharpite documentation version');
export const packageVersion = version;
