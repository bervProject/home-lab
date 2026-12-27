// Fails if the built dashboard references remote fonts or stylesheets.
// Scans .html and .css files only; JS strings and SVG namespace URIs are ignored.
import { readdirSync, readFileSync, statSync, existsSync } from 'node:fs';
import { join, extname, resolve } from 'node:path';

const root = resolve(process.argv[2] ?? process.env.DASHBOARD_OUT_DIR ?? 'dist');
if (!existsSync(root)) {
  console.error(`Offline asset check: output folder not found: ${root}`);
  process.exit(2);
}

const REMOTE = /^\s*(?:https?:)?\/\//i;
const patterns = {
  html: [
    // <link ... href="http(s)://...">
    { name: 'link href', re: /<link\b[^>]*?\bhref\s*=\s*["']?\s*((?:https?:)?\/\/[^"'\s>]+)/gi },
    // inline <style> and style="" content is covered by the CSS patterns below
  ],
  css: [],
};
const cssPatterns = [
  { name: 'css url()', re: /url\(\s*["']?\s*((?:https?:)?\/\/[^"')\s]+)/gi },
  { name: '@import', re: /@import\s+(?:url\(\s*)?["']?\s*((?:https?:)?\/\/[^"')\s;]+)/gi },
];

function* walk(dir) {
  for (const name of readdirSync(dir)) {
    const p = join(dir, name);
    if (statSync(p).isDirectory()) yield* walk(p);
    else yield p;
  }
}

const findings = [];
for (const file of walk(root)) {
  const ext = extname(file).toLowerCase();
  if (ext !== '.html' && ext !== '.css') continue;
  const text = readFileSync(file, 'utf8');
  const list = ext === '.html' ? [...patterns.html, ...cssPatterns] : cssPatterns;
  for (const { name, re } of list) {
    for (const m of text.matchAll(re)) {
      if (REMOTE.test(m[1])) findings.push(`${file}: ${name}: ${m[1]}`);
    }
  }
}

if (findings.length > 0) {
  console.error('Offline asset check failed. Remote font or stylesheet URLs found:');
  for (const f of findings) console.error(`  ${f}`);
  process.exit(1);
}
console.log(`Offline asset check passed (${root}).`);
