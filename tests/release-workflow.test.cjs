const assert = require('node:assert/strict');
const fs = require('node:fs');
const crypto = require('node:crypto');
const test = require('node:test');
const { spawnSync } = require('node:child_process');

const yaml = fs.readFileSync('.github/workflows/release.yml', 'utf8');
const scripts = [...yaml.matchAll(/^          script: \|\r?\n((?:^            .*\r?\n|^\r?\n)*)/gm)]
  .map(match => match[1].replace(/^            /gm, ''));
const AsyncFunction = Object.getPrototypeOf(async function () {}).constructor;
const context = { repo: { owner: 'owner', repo: 'repo' } };
const sha = 'a'.repeat(40);
const changelog = '**Full Changelog**: https://github.com/owner/repo/compare/v1.0.0...v1.2.3';

function fixture() {
  const draft = { id: 42, draft: true, tag_name: 'v1.2.3', target_commitish: 'master', body: 'Release notes' };
  const calls = { uploads: [], updates: [], outputs: {} };
  const github = { rest: { repos: {}, git: {} } };
  const repos = github.rest.repos;
  repos.listReleases = async () => [draft];
  repos.getRelease = async () => ({ data: { ...draft } });
  repos.getCommit = async () => ({ data: { sha } });
  repos.generateReleaseNotes = async () => ({ data: { body: changelog } });
  const assets = [];
  repos.listReleaseAssets = async () => assets;
  repos.uploadReleaseAsset = async args => {
    calls.uploads.push(args);
    assets.push({ name: args.name, digest: 'sha256:' + crypto.createHash('sha256').update(args.data).digest('hex') });
  };
  repos.updateRelease = async args => calls.updates.push(args);
  github.rest.git.getRef = async () => { const error = new Error('missing'); error.status = 404; throw error; };
  github.rest.git.getTag = async () => { throw new Error('unexpected tag'); };
  github.paginate = async (operation, args) => operation(args);
  const core = { setOutput: (name, value) => { calls.outputs[name] = value; } };
  const environment = { env: { RELEASE_ID: '42', RELEASE_TAG: 'v1.2.3', RELEASE_TARGET: 'master', RELEASE_SHA: sha, RELEASE_PRERELEASE: 'false' } };
  const fakeFs = { readFileSync: path => Buffer.from(path) };
  const fakeRequire = name => name === 'fs' ? fakeFs : require(name);
  const run = index => new AsyncFunction('github', 'context', 'core', 'require', 'process', scripts[index])
    (github, context, core, fakeRequire, environment);
  return { draft, calls, github, environment, assets, run };
}

test('draft target is resolved and version comes from the tag', async () => {
  assert.equal(scripts.length, 2);
  const f = fixture();
  await f.run(0);
  assert.equal(f.calls.outputs.sha, sha);
  assert.equal(f.calls.outputs.version, '1.2.3');
  f.draft.tag_name = 'v1.2.3;unsafe';
  await assert.rejects(f.run(0), /valid three-part version/);
});

test('prerelease tags retain their suffix and prerelease setting', async () => {
  const f = fixture();
  f.draft.tag_name = 'v1.2.3-beta.1';
  f.draft.prerelease = true;
  f.environment.env.RELEASE_TAG = f.draft.tag_name;
  f.environment.env.RELEASE_PRERELEASE = 'true';
  await f.run(0);
  assert.equal(f.calls.outputs.version, '1.2.3-beta.1');
  assert.equal(f.calls.outputs.numeric_version, '1.2.3');
  await f.run(1);
  assert.equal(f.calls.updates[0].prerelease, true);
  assert.equal(f.calls.updates[0].draft, false);
  assert.equal(f.calls.updates[0].make_latest, 'false');
});

test('rejects a prerelease tag when the draft is marked as a stable release', async () => {
  const f = fixture();
  f.draft.tag_name = 'v1.2.3-beta.1';
  await assert.rejects(f.run(0), /requires the prerelease option/);
});

test('an existing annotated tag takes precedence over the draft target', async () => {
  const f = fixture();
  f.github.rest.git.getRef = async () => ({ data: { object: { type: 'tag', sha: 'tag-object' } } });
  f.github.rest.git.getTag = async () => ({ data: { object: { type: 'commit', sha } } });
  f.github.rest.repos.getCommit = async args => {
    assert.equal(args.ref, sha);
    return { data: { sha } };
  };
  await f.run(0);
  await f.run(1);
  assert.equal(f.calls.outputs.sha, sha);
  assert.equal(f.calls.updates[0].target_commitish, undefined);
});

test('release is published with tested target, existing notes, changelog, and both assets', async () => {
  const f = fixture();
  await f.run(1);
  assert.deepEqual(f.calls.uploads.map(x => x.name), ['RuneshapePriceChecker.zip', 'RuneshapePriceChecker-Installer.exe']);
  assert.equal(f.calls.updates[0].draft, false);
  assert.equal(f.calls.updates[0].target_commitish, sha);
  assert.equal(f.calls.updates[0].body, `Release notes\n\n${changelog}`);
});

test('an upload failure prevents publishing', async () => {
  const f = fixture();
  f.github.rest.repos.uploadReleaseAsset = async () => { throw new Error('upload failed'); };
  await assert.rejects(f.run(1), /Uploading release asset failed/);
  assert.equal(f.calls.updates.length, 0);
});

test('matching existing assets and changelog are preserved on retry', async () => {
  const f = fixture();
  f.draft.body += `\n\n${changelog}`;
  f.github.rest.repos.listReleaseAssets = async () => ['RuneshapePriceChecker.zip', 'RuneshapePriceChecker-Installer.exe'].map(name => ({
    name,
    digest: 'sha256:' + crypto.createHash('sha256').update(`bin/Release/${name}`).digest('hex'),
  }));
  await f.run(1);
  assert.equal(f.calls.uploads.length, 0);
  assert.equal(f.calls.updates[0].body, f.draft.body);
});

test('changed target and conflicting assets stop release updates', async () => {
  const moved = fixture();
  moved.github.rest.repos.getCommit = async () => ({ data: { sha: 'b'.repeat(40) } });
  await assert.rejects(moved.run(1), /moved during the build/);
  assert.equal(moved.calls.uploads.length, 0);
  const conflict = fixture();
  conflict.github.rest.repos.listReleaseAssets = async () => [{ name: 'RuneshapePriceChecker.zip', digest: 'sha256:other' }];
  await assert.rejects(conflict.run(1), /different or unverifiable/);
  assert.equal(conflict.calls.uploads.length, 0);
  assert.equal(conflict.calls.updates.length, 0);
});

test('draft changes during upload prevent the release update', async () => {
  const f = fixture();
  f.github.rest.repos.uploadReleaseAsset = async args => {
    f.calls.uploads.push(args);
    f.draft.target_commitish = 'other-branch';
  };
  await assert.rejects(f.run(1), /draft release changed/);
  assert.equal(f.calls.updates.length, 0);
});

test('prerelease status changes during upload prevent publishing', async () => {
  const f = fixture();
  f.github.rest.repos.uploadReleaseAsset = async () => { f.draft.prerelease = true; };
  await assert.rejects(f.run(1), /draft release changed/);
  assert.equal(f.calls.updates.length, 0);
});

test('unexpected attachments are blocked without printing their names', async () => {
  const f = fixture();
  f.assets.push({ name: 'fake-sensitive-filename.txt' });
  await assert.rejects(f.run(1), error => /unexpected attachment/.test(error.message) &&
    !error.message.includes('fake-sensitive-filename'));
  assert.equal(f.calls.uploads.length, 0);
  assert.equal(f.calls.updates.length, 0);
});

test('attachments added during upload are checked before publishing', async () => {
  const f = fixture();
  const upload = f.github.rest.repos.uploadReleaseAsset;
  f.github.rest.repos.uploadReleaseAsset = async args => {
    await upload(args);
    if (f.assets.length === 2) f.assets.push({ name: 'unverified.txt' });
  };
  await assert.rejects(f.run(1), /unexpected attachment/);
  assert.equal(f.calls.updates.length, 0);
});

const syntheticMarker = 'SYNTHETIC_RELEASE_SECRET_DO_NOT_PRINT';
function readPowerShellStep(name) {
  const step = yaml.split(/^      - name: /m).find(candidate => candidate.startsWith(name + '\n') || candidate.startsWith(name + '\r\n'));
  assert.ok(step, 'release step must exist');
  const commands = step.split(/^        run: \|\r?\n/m)[1];
  assert.ok(commands, 'release step must define inline PowerShell commands');
  return commands.replace(/^          /gm, '').trimEnd();
}

function runPowerShell(commands, preamble, environment) {
  const result = spawnSync('powershell', ['-NoProfile', '-NonInteractive', '-Command',
    "$ErrorActionPreference = 'Stop'; " + preamble + '\n' + commands], {
    encoding: 'utf8', env: { ...process.env, ...environment, RELEASE_FIXTURE_MARKER: syntheticMarker }
  });
  assert.ifError(result.error);
  const output = result.stdout + result.stderr;
  assert.ok(!output.includes(syntheticMarker), 'secret-bearing output must stay out of both log streams');
  return { code: result.status, output };
}

test('secret-bearing publish stays quiet and rejects a DSN with a private key', () => {
  const commands = readPowerShellStep('Publish, test, and package release').split(/^\$exe = /m)[0] +
    "\nif (Test-Path Env:SentryDsn) { throw 'DSN remained in the environment.' }";
  const fakeDotnet = `function dotnet {
    Write-Output $env:RELEASE_FIXTURE_MARKER
    Write-Warning $env:RELEASE_FIXTURE_MARKER
    $global:LASTEXITCODE = [int]$env:RELEASE_FIXTURE_EXIT
  }`;
  const dsn = 'https://' + 'a'.repeat(32) + '@o1.ingest.us.sentry.io/123';
  assert.equal(runPowerShell(commands, fakeDotnet, { SentryDsn: dsn, RELEASE_FIXTURE_EXIT: '0' }).code, 0);
  const failed = runPowerShell(commands, fakeDotnet, { SentryDsn: dsn, RELEASE_FIXTURE_EXIT: '1' });
  assert.equal(failed.code, 1);
  assert.match(failed.output, /Release build, tests, or packaging failed/);
  const invalid = runPowerShell(commands, "function dotnet { throw 'Unexpected publish invocation.' }",
    { SentryDsn: dsn.replace('@', ':' + syntheticMarker + '@') });
  assert.equal(invalid.code, 1);
  assert.match(invalid.output, /public HTTPS Sentry DSN with no private key/);
});

test('Sentry output stays private on success, upload failure and malformed debug output', () => {
  assert.match(yaml, /SENTRY_AUTH_TOKEN:\s*\$\{\{ secrets\.SENTRY_DEBUG_UPLOAD_TOKEN \}\}/);
  const commands = readPowerShellStep('Upload executable debug information to Sentry');
  const fakeSentry = `function sentry-cli {
    $global:LASTEXITCODE = 0
    if ($args[1] -eq 'check') {
      if ($env:RELEASE_FIXTURE_MODE -eq 'invalid-json') { return ('{' + $env:RELEASE_FIXTURE_MARKER) }
      return '{"is_usable":true,"type":"pe","variants":[{"arch":"x86_64","debug_id":"aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"}],"features":"unwind"}'
    }
    Write-Output $env:RELEASE_FIXTURE_MARKER
    Write-Warning $env:RELEASE_FIXTURE_MARKER
    if ($env:RELEASE_FIXTURE_MODE -eq 'fail-upload') { $global:LASTEXITCODE = 1 }
    if ($env:RELEASE_FIXTURE_MODE -eq 'forbidden') { Write-Output ('http status: 403 ' + $env:RELEASE_FIXTURE_MARKER); $global:LASTEXITCODE = 1 }
    if ($env:RELEASE_FIXTURE_MODE -eq 'network') { Write-Output ('Could not connect ' + $env:RELEASE_FIXTURE_MARKER); $global:LASTEXITCODE = 1 }
  }
  function Invoke-RestMethod {
    if ($env:RELEASE_FIXTURE_MODE -eq 'missing-file') { return @() }
    if ($env:RELEASE_FIXTURE_MODE -eq 'api-error') { throw $env:RELEASE_FIXTURE_MARKER }
    return @{ debugId = 'aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee'; symbolType = 'pe'; cpuName = 'x86_64'; data = @{ features = @('unwind') } }
  }`;
  const run = mode => runPowerShell(commands, fakeSentry, {
    RELEASE_FIXTURE_MODE: mode, SENTRY_AUTH_TOKEN: syntheticMarker, SENTRY_ORG: 'fixture', SENTRY_PROJECT: 'fixture'
  });
  assert.equal(run('success').code, 0);
  const failed = run('fail-upload');
  assert.equal(failed.code, 1);
  assert.match(failed.output, /Sentry debug-file upload failed/);
  const forbidden = run('forbidden');
  assert.equal(forbidden.code, 1);
  assert.match(forbidden.output, /HTTP 403/);
  const network = run('network');
  assert.equal(network.code, 1);
  assert.match(network.output, /network or TLS error/);
  const missing = run('missing-file');
  assert.equal(missing.code, 1);
  assert.match(missing.output, /expected x64 unwind information was not confirmed/);
  const apiError = run('api-error');
  assert.equal(apiError.code, 1);
  assert.match(apiError.output, /expected x64 unwind information was not confirmed/);
  const invalid = run('invalid-json');
  assert.equal(invalid.code, 1);
  assert.match(invalid.output, /Sentry debug-file verification failed/);
});
