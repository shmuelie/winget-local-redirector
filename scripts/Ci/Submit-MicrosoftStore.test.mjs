import assert from 'node:assert/strict';
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import test from 'node:test';

import {
  compareVersions,
  evaluateStoreSubmissionGate,
  mergeSubmissionPayload,
  pollCommitStatus,
  readStoreProductId,
  readZipEntries,
  redactSensitiveText,
  submitToMicrosoftStore,
  uploadZipToBlobSas,
  writeZipFile,
} from './Submit-MicrosoftStore.mjs';

function makeJsonResponse(status, body) {
  return {
    ok: status >= 200 && status < 300,
    status,
    async json() { return body; },
    async text() { return typeof body === 'string' ? body : JSON.stringify(body); },
  };
}

test('evaluateStoreSubmissionGate enforces release-intent rules', () => {
  assert.deepEqual(
    evaluateStoreSubmissionGate({ eventName: 'pull_request', ref: 'refs/tags/v0.8.0', isPrerelease: false, isLatestStable: true, submitToStore: true }),
    { shouldSubmit: false, reason: 'pull-request' },
  );
  assert.deepEqual(
    evaluateStoreSubmissionGate({ eventName: 'push', ref: 'refs/heads/main', isPrerelease: false, isLatestStable: true, submitToStore: false }),
    { shouldSubmit: false, reason: 'not-a-release-tag' },
  );
  assert.deepEqual(
    evaluateStoreSubmissionGate({ eventName: 'push', ref: 'refs/tags/v0.8.0-rc.1', isPrerelease: true, isLatestStable: true, submitToStore: false }),
    { shouldSubmit: false, reason: 'prerelease-tag' },
  );
  assert.deepEqual(
    evaluateStoreSubmissionGate({ eventName: 'push', ref: 'refs/tags/v0.6.0', isPrerelease: false, isLatestStable: false, submitToStore: false }),
    { shouldSubmit: false, reason: 'historical-stable-tag' },
  );
  assert.deepEqual(
    evaluateStoreSubmissionGate({ eventName: 'push', ref: 'refs/tags/v0.8.0', isPrerelease: false, isLatestStable: true, submitToStore: false }),
    { shouldSubmit: true, reason: 'latest-stable-tag-push' },
  );
  assert.deepEqual(
    evaluateStoreSubmissionGate({ eventName: 'workflow_dispatch', ref: 'refs/tags/v0.8.0', isPrerelease: false, isLatestStable: true, submitToStore: false }),
    { shouldSubmit: false, reason: 'manual-run-opt-in-required' },
  );
  assert.deepEqual(
    evaluateStoreSubmissionGate({ eventName: 'workflow_dispatch', ref: 'refs/tags/v0.8.0', isPrerelease: false, isLatestStable: false, submitToStore: true }),
    { shouldSubmit: true, reason: 'manual-explicit-submit' },
  );
});

test('redactSensitiveText scrubs secrets, Bearer tokens, and SAS params', () => {
  const input = 'Authorization: Bearer eyJhbGciOi.abc123 PUT https://blob.core.windows.net/c/b?sv=2024&sig=SuperSig%3D&se=2026 secret=my-top-secret';
  const redacted = redactSensitiveText(input, ['my-top-secret']);
  assert.ok(!redacted.includes('my-top-secret'));
  assert.ok(!redacted.includes('SuperSig'));
  assert.ok(!redacted.includes('eyJhbGciOi'));
  assert.ok(redacted.includes('Bearer [REDACTED]'));
  assert.ok(redacted.includes('sig=[REDACTED]'));
});

test('mergeSubmissionPayload preserves Pricing v2, forces Manual publish, and merges delta images/trailers', () => {
  const cloned = {
    pricing: { priceId: 'Free', marketSpecificPricings: { US: 'Free' }, pricingVersion: 2 },
    targetPublishMode: 'Immediate',
    applicationPackages: [{ fileName: 'old.msixupload', version: '0.6.0.0', fileStatus: 'Uploaded' }],
    listings: {
      'en-us': {
        baseListing: {
          title: 'Local Redirector for WinGet',
          description: 'Old description',
          images: [
            { fileName: 'assets/store-logo-300x300.png', imageType: 'Icon', fileStatus: 'Uploaded', description: 'Old icon' },
            { fileName: 'screenshots/01-tray.png', imageType: 'Screenshot', fileStatus: 'Uploaded', description: 'Old caption' },
            { fileName: 'screenshots/02-removed.png', imageType: 'Screenshot', fileStatus: 'Uploaded', description: 'Remove me' },
          ],
        },
      },
    },
    trailers: [
      {
        id: 'tr-1',
        videoFileName: 'trailers/01-wlr-overview.mp4',
        trailerAssets: {
          'en-us': {
            title: 'Overview',
            imageList: [{ fileName: 'trailers/01-wlr-overview-thumbnail.png', fileStatus: 'Uploaded', description: 'Thumb' }],
            closedCaptions: [{ fileName: 'trailers/01-wlr-overview.en-US.vtt', fileStatus: 'Uploaded' }],
          },
        },
      },
    ],
  };

  const delta = {
    notesForCertification: 'Updated cert notes',
    listings: {
      'en-US': {
        baseListing: {
          releaseNotes: 'New in 0.7.0',
          images: [
            { fileName: 'assets/store-logo-300x300.png', imageType: 'Icon', fileStatus: 'PendingUpload', description: 'New icon' },
            { fileName: 'screenshots/01-tray.png', imageType: 'Screenshot', fileStatus: 'Uploaded', description: 'New caption' },
            { fileName: 'screenshots/02-removed.png', imageType: 'Screenshot', fileStatus: 'PendingDelete' },
          ],
        },
      },
    },
    trailers: [
      {
        videoFileName: 'trailers/01-wlr-overview.mp4',
        videoFileStatus: 'Uploaded',
        trailerAssets: {
          'en-US': {
            title: 'Overview',
            imageList: [{ fileName: 'trailers/01-wlr-overview-thumbnail.png', fileStatus: 'Uploaded', description: 'Thumb' }],
            closedCaptions: [{ fileName: 'trailers/01-wlr-overview.en-US.vtt', fileStatus: 'PendingUpload' }],
          },
        },
      },
    ],
  };

  const { payload, requiredListingFiles } = mergeSubmissionPayload({
    clonedSubmission: cloned,
    msixuploadFileName: 'winget-local-redirector-v0.7.0.msixupload',
    deltaSubmissionApi: delta,
  });

  assert.deepEqual(payload.pricing, cloned.pricing);
  assert.equal(payload.targetPublishMode, 'Manual');
  assert.equal(payload.notesForCertification, 'Updated cert notes');
  assert.equal(payload.applicationPackages[0].fileStatus, 'PendingDelete');
  assert.deepEqual(payload.applicationPackages[1], { fileName: 'winget-local-redirector-v0.7.0.msixupload', fileStatus: 'PendingUpload' });

  const enBase = payload.listings['en-us'].baseListing;
  assert.equal(enBase.description, 'Old description');
  assert.equal(enBase.releaseNotes, 'New in 0.7.0');
  assert.equal(enBase.images.find(i => i.fileName === 'screenshots/01-tray.png').description, 'New caption');
  assert.equal(enBase.images.find(i => i.fileName === 'screenshots/02-removed.png').fileStatus, 'PendingDelete');
  assert.equal(enBase.images.filter(i => i.fileName === 'assets/store-logo-300x300.png' && i.fileStatus === 'PendingDelete').length, 1);
  assert.equal(enBase.images.filter(i => i.fileName === 'assets/store-logo-300x300.png' && i.fileStatus === 'PendingUpload').length, 1);

  // Only the modified icon and modified .vtt should be staged for upload (NOT unchanged .mp4, thumbnail, or caption-only screenshot)
  assert.deepEqual(requiredListingFiles, [
    'assets/store-logo-300x300.png',
    'trailers/01-wlr-overview.en-US.vtt',
  ]);
});

test('uploadZipToBlobSas supports single-PUT and chunked block-list with retry', async () => {
  const dir = mkdtempSync(join(tmpdir(), 'wlr-sas-test-'));
  try {
    const zipPath = join(dir, 'sample.zip');
    writeFileSync(zipPath, Buffer.alloc(100, 0x41));

    let singleCalls = 0;
    const rSingle = await uploadZipToBlobSas({
      sasUrl: 'https://blob.example/sub.zip?sig=secret',
      zipPath,
      singlePutMaxBytes: 1024,
      sleepImpl: async () => {},
      fetchImpl: async () => {
        singleCalls++;
        if (singleCalls === 1) return makeJsonResponse(503, 'transient');
        return makeJsonResponse(201, '');
      },
    });
    assert.equal(rSingle.mode, 'single-put');
    assert.equal(singleCalls, 2);

    const chunkCalls = [];
    const rChunk = await uploadZipToBlobSas({
      sasUrl: 'https://blob.example/sub.zip?sig=secret',
      zipPath,
      singlePutMaxBytes: 30,
      blockSizeBytes: 40,
      sleepImpl: async () => {},
      fetchImpl: async (url, opts) => {
        chunkCalls.push({ url, method: opts.method, len: opts.body.length });
        return makeJsonResponse(201, '');
      },
    });
    assert.equal(rChunk.mode, 'block-list');
    assert.equal(rChunk.blocks, 3);
    assert.equal(chunkCalls.length, 4);
    assert.ok(chunkCalls[3].url.includes('comp=blocklist'));
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
});

test('pollCommitStatus handles polling, success, and terminal failure', async () => {
  let step = 0;
  const ok = await pollCommitStatus({
    submissionId: 'sub-1',
    intervalMs: 1,
    timeoutMs: 5000,
    sleepImpl: async () => {},
    fetchStatus: async () => (++step < 2 ? { status: 'CommitStarted' } : { status: 'PreProcessing', statusDetails: { warnings: [] } }),
  });
  assert.equal(ok.status, 'PreProcessing');

  await assert.rejects(
    () => pollCommitStatus({
      submissionId: 'sub-2',
      intervalMs: 1,
      timeoutMs: 5000,
      sleepImpl: async () => {},
      fetchStatus: async () => ({ status: 'CommitFailed', statusDetails: { errors: [{ code: 'InvalidImage', details: 'bad size' }] } }),
    }),
    /CommitFailed.*InvalidImage/,
  );
});

test('submitToMicrosoftStore end-to-end mocked lifecycle, dry-run, idempotency, and draft guard', async () => {
  const dir = mkdtempSync(join(tmpdir(), 'wlr-submit-e2e-'));
  try {
    const listingPath = join(dir, 'listing.json');
    writeFileSync(listingPath, JSON.stringify({ product: { storeProductId: '9PPSMF6G2GCF' } }));
    const msixuploadPath = join(dir, 'winget-local-redirector-v0.8.0.msixupload');
    writeFileSync(msixuploadPath, Buffer.from('FAKE-MSIXUPLOAD'));
    const storeZipPath = join(dir, 'store-listing.zip');
    writeZipFile(storeZipPath, [
      {
        name: 'submission-api.json',
        data: Buffer.from(JSON.stringify({
          listings: {
            'en-US': {
              baseListing: {
                releaseNotes: 'What is new in 0.8.0',
                images: [{ fileName: 'assets/store-logo-300x300.png', fileStatus: 'PendingUpload', imageType: 'Icon', description: 'Icon' }],
              },
            },
          },
        })),
      },
      { name: 'assets/store-logo-300x300.png', data: Buffer.from('PNG-DATA') },
    ]);

    assert.equal(readStoreProductId(listingPath), '9PPSMF6G2GCF');
    assert.throws(() => readStoreProductId(listingPath, '9WRONG000000'), /does not match/);
    assert.equal(compareVersions('0.8.0.0', '0.7.0.0') > 0, true);

    // Dry-run succeeds with zero HTTP calls
    const dry = await submitToMicrosoftStore({
      listingJsonPath: listingPath,
      msixuploadPath,
      storeListingZipPath: storeZipPath,
      packageVersion: '0.8.0.0',
      dryRun: true,
      log: () => {},
    });
    assert.equal(dry.mode, 'dry-run');
    assert.deepEqual(dry.uploadFiles, ['winget-local-redirector-v0.8.0.msixupload', 'assets/store-logo-300x300.png']);

    // Idempotent rerun when pending submission already contains version 0.8.0.0 in Certification
    const idemp = await submitToMicrosoftStore({
      listingJsonPath: listingPath,
      msixuploadPath,
      storeListingZipPath: storeZipPath,
      packageVersion: '0.8.0.0',
      tenantId: 'tenant.onmicrosoft.com',
      clientId: 'cid',
      clientSecret: 'csec',
      sleepImpl: async () => {},
      log: () => {},
      fetchImpl: async (url) => {
        if (url.includes('/oauth2/token')) return makeJsonResponse(200, { access_token: 'tok', expires_in: 3600 });
        if (url.endsWith('/applications/9PPSMF6G2GCF')) return makeJsonResponse(200, { pendingApplicationSubmission: { id: 'sub-99' } });
        if (url.endsWith('/submissions/sub-99')) return makeJsonResponse(200, { id: 'sub-99', applicationPackages: [{ version: '0.8.0.0', fileStatus: 'Uploaded' }] });
        if (url.endsWith('/submissions/sub-99/status')) return makeJsonResponse(200, { status: 'Certification' });
        throw new Error(`Unexpected URL ${url}`);
      },
    });
    assert.equal(idemp.mode, 'already-submitted');
    assert.equal(idemp.submissionId, 'sub-99');

    // Full new submission lifecycle (POST -> Blob PUT -> PUT -> commit -> status poll)
    let uploadedZipEntries = null;
    let putPayload = null;
    const submitted = await submitToMicrosoftStore({
      listingJsonPath: listingPath,
      msixuploadPath,
      storeListingZipPath: storeZipPath,
      packageVersion: '0.8.0.0',
      tenantId: 'tenant.onmicrosoft.com',
      clientId: 'cid',
      clientSecret: 'csec',
      pollIntervalMs: 1,
      sleepImpl: async () => {},
      log: () => {},
      fetchImpl: async (url, opts = {}) => {
        if (url.includes('/oauth2/token')) return makeJsonResponse(200, { access_token: 'tok', expires_in: 3600 });
        if (url.endsWith('/applications/9PPSMF6G2GCF')) {
          return makeJsonResponse(200, { lastPublishedApplicationSubmission: { id: 'sub-old' } });
        }
        if (url.endsWith('/submissions/sub-old')) {
          return makeJsonResponse(200, { applicationPackages: [{ version: '0.7.0.0', fileStatus: 'Uploaded' }] });
        }
        if (opts.method === 'POST' && url.endsWith('/submissions')) {
          return makeJsonResponse(201, {
            id: 'sub-new',
            fileUploadUrl: 'https://blob.example/upload.zip?sig=secret',
            pricing: { priceId: 'Free', pricingVersion: 2 },
            applicationPackages: [{ fileName: 'old.msixupload', version: '0.7.0.0', fileStatus: 'Uploaded' }],
            listings: { 'en-us': { baseListing: { images: [] } } },
          });
        }
        if (url.startsWith('https://blob.example/upload.zip')) {
          const tmp = join(dir, 'captured-upload.zip');
          writeFileSync(tmp, opts.body);
          uploadedZipEntries = [...readZipEntries(tmp).keys()].sort();
          return makeJsonResponse(201, '');
        }
        if (opts.method === 'PUT' && url.endsWith('/submissions/sub-new')) {
          putPayload = JSON.parse(opts.body);
          return makeJsonResponse(200, putPayload);
        }
        if (opts.method === 'POST' && url.endsWith('/submissions/sub-new/commit')) {
          return makeJsonResponse(202, {});
        }
        if (url.endsWith('/submissions/sub-new/status')) {
          return makeJsonResponse(200, { status: 'PreProcessing' });
        }
        throw new Error(`Unexpected request ${opts.method} ${url}`);
      },
    });
    assert.equal(submitted.mode, 'submitted');
    assert.equal(submitted.submissionId, 'sub-new');
    assert.deepEqual(uploadedZipEntries, ['assets/store-logo-300x300.png', 'winget-local-redirector-v0.8.0.msixupload']);
    assert.equal(putPayload.targetPublishMode, 'Manual');
    assert.deepEqual(putPayload.pricing, { priceId: 'Free', pricingVersion: 2 });
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
});
