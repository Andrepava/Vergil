import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { mkdtempSync, rmSync } from 'node:fs';
import { createServer } from 'node:http';
import { once } from 'node:events';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import { build } from 'esbuild';

test('mounted Settings and Quick Jump retain exclusive keyboard ownership in English and Italian',
  () => runFixture('modalOwnership'));
test('WinGet recovery controls follow backend eligibility in English and Italian',
  () => runFixture('winGetRecovery'));

async function runFixture(name) {
  const bundle = await build({
    entryPoints: [fileURLToPath(new URL(`./fixtures/${name}.jsx`, import.meta.url))],
    bundle: true, write: false, jsx: 'automatic', define: { 'process.env.NODE_ENV': '"production"' }
  });
  const base = resolve(tmpdir());
  const dir = mkdtempSync(join(base, 'vergil-modal-'));
  const script = bundle.outputFiles[0].text.replaceAll('</script', '<\\/script');
  const html = '<!doctype html><meta charset="UTF-8"><body><div id="root"></div><script>' + script + '</script>';
  const result = Promise.withResolvers();
  const server = createServer(async (req, res) => {
    if (req.url !== '/fixture') { res.writeHead(404).end(); return; }
    if (req.method === 'POST') {
      let report = '';
      for await (const chunk of req) report += chunk;
      res.end();
      result.resolve(report);
    } else res.writeHead(200, { 'Content-Type': 'text/html; charset=utf-8' }).end(html);
  });
  let browserProcess;
  const timer = setTimeout(() => result.reject(new Error('Browser fixture timed out')), 30000);
  try {
    server.listen(0, '127.0.0.1');
    await once(server, 'listening');
    const browser = process.env.VERGIL_TEST_BROWSER || join(process.env['ProgramFiles(x86)'], 'Microsoft/Edge/Application/msedge.exe');
    const args = /firefox(?:\.exe)?$/i.test(browser) ? ['-headless', '-no-remote', '-profile', dir] : ['--headless', '--user-data-dir=' + dir];
    browserProcess = spawn(browser, [...args, 'http://127.0.0.1:' + server.address().port + '/fixture'], { windowsHide: true, stdio: 'ignore' });
    browserProcess.once('error', result.reject);
    browserProcess.once('exit', code => result.reject(new Error('Browser exited with code ' + code)));
    assert.equal(await result.promise, 'PASS');
  } finally {
    clearTimeout(timer);
    server.close();
    if (browserProcess?.pid && browserProcess.exitCode === null) {
      const closed = once(browserProcess, 'close');
      browserProcess.kill();
      await closed;
    }
    if (dirname(dir) === base) rmSync(dir, { recursive: true, force: true, maxRetries: 8, retryDelay: 100 });
  }
}
