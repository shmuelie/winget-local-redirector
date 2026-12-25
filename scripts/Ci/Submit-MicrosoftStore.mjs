import { appendFileSync, existsSync, mkdtempSync, readFileSync, rmSync, statSync, writeFileSync } from 'node:fs';
import { open } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { basename, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { deflateRawSync, inflateRawSync } from 'node:zlib';

const STORE_API_RESOURCE = 'https://manage.devcenter.microsoft.com';
const STORE_API_BASE_DEFAULT = 'https://manage.devcenter.microsoft.com/v1.0/my';
const TOKEN_ENDPOINT_BASE_DEFAULT = 'https://login.microsoftonline.com';

const COMMITTED_SUCCESS_STATUSES = new Set([
  'PreProcessing',
  'Certification',
  'Release',
  'PendingPublication',
  'Publishing',
  'Published',
]);

const TERMINAL_FAILURE_STATUSES = new Set([
  'CommitFailed',
  'PreProcessingFailed',
  'CertificationFailed',
  'ReleaseFailed',
  'PublishFailed',
  'Canceled',
]);

const REPLACEABLE_DRAFT_STATUSES = new Set([
  'PendingCommit',
  'CommitFailed',
]);

const RETRYABLE_HTTP_STATUSES = new Set([429, 500, 502, 503, 504]);

// ---------------------------------------------------------------------------
// Minimal zero-dependency ZIP reader & writer (STORE / DEFLATE)
// ---------------------------------------------------------------------------

const CRC32_TABLE = (() => {
  const table = new Uint32Array(256);
  for (let i = 0; i < 256; i++) {
    let c = i;
    for (let k = 0; k < 8; k++) {
      c = (c & 1) ? (0xedb88320 ^ (c >>> 1)) : (c >>> 1);
    }
    table[i] = c >>> 0;
  }
  return table;
})();

function crc32(buffer) {
  let crc = 0xffffffff;
  for (let i = 0; i < buffer.length; i++) {
    crc = CRC32_TABLE[(crc ^ buffer[i]) & 0xff] ^ (crc >>> 8);
  }
  return (crc ^ 0xffffffff) >>> 0;
}

export function readZipEntries(zipPath) {
  const buf = readFileSync(zipPath);
  let eocdOffset = -1;
  const minOffset = Math.max(0, buf.length - 65557);
  for (let i = buf.length - 22; i >= minOffset; i--) {
    if (buf.readUInt32LE(i) === 0x06054b50) {
      eocdOffset = i;
      break;
    }
  }
  if (eocdOffset < 0) {
    throw new Error(`Invalid ZIP archive (missing EOCD): ${zipPath}`);
  }

  const totalEntries = buf.readUInt16LE(eocdOffset + 10);
  const cdOffset = buf.readUInt32LE(eocdOffset + 16);
  const entries = new Map();
  let offset = cdOffset;

  for (let i = 0; i < totalEntries; i++) {
    if (buf.readUInt32LE(offset) !== 0x02014b50) {
      throw new Error(`Invalid ZIP central directory entry in ${zipPath}`);
    }
    const method = buf.readUInt16LE(offset + 10);
    const compressedSize = buf.readUInt32LE(offset + 20);
    const nameLen = buf.readUInt16LE(offset + 28);
    const extraLen = buf.readUInt16LE(offset + 30);
    const commentLen = buf.readUInt16LE(offset + 32);
    const localHeaderOffset = buf.readUInt32LE(offset + 42);
    const name = buf.subarray(offset + 46, offset + 46 + nameLen).toString('utf8').replace(/\\/g, '/');
    offset += 46 + nameLen + extraLen + commentLen;

    if (name.endsWith('/')) continue;

    if (buf.readUInt32LE(localHeaderOffset) !== 0x04034b50) {
      throw new Error(`Invalid ZIP local file header for '${name}' in ${zipPath}`);
    }
    const localNameLen = buf.readUInt16LE(localHeaderOffset + 26);
    const localExtraLen = buf.readUInt16LE(localHeaderOffset + 28);
    const dataStart = localHeaderOffset + 30 + localNameLen + localExtraLen;
    const raw = buf.subarray(dataStart, dataStart + compressedSize);
    let data;
    if (method === 0) {
      data = Buffer.from(raw);
    } else if (method === 8) {
      data = inflateRawSync(raw);
    } else {
      throw new Error(`Unsupported ZIP compression method ${method} for '${name}' in ${zipPath}`);
    }
    entries.set(name, data);
  }
  return entries;
}

export function writeZipFile(destinationPath, files) {
  const localParts = [];
  const centralParts = [];
  let offset = 0;

  for (const file of files) {
    const normalizedName = String(file.name).replace(/\\/g, '/').replace(/^\/+/, '');
    if (!normalizedName || normalizedName.includes('..')) {
      throw new Error(`Unsafe ZIP entry path '${file.name}'.`);
    }
    const nameBuf = Buffer.from(normalizedName, 'utf8');
    const uncompressed = Buffer.isBuffer(file.data) ? file.data : Buffer.from(file.data);
    const checksum = crc32(uncompressed);
    const shouldCompress = file.compress !== false && !/\.(msixupload|zip|png|mp4)$/i.test(normalizedName);
    const compressed = shouldCompress ? deflateRawSync(uncompressed) : uncompressed;
    const method = shouldCompress ? 8 : 0;

    const localHeader = Buffer.alloc(30);
    localHeader.writeUInt32LE(0x04034b50, 0);
    localHeader.writeUInt16LE(20, 4);
    localHeader.writeUInt16LE(0x0800, 6);
    localHeader.writeUInt16LE(method, 8);
    localHeader.writeUInt16LE(0, 10);
    localHeader.writeUInt16LE(0, 12);
    localHeader.writeUInt32LE(checksum, 14);
    localHeader.writeUInt32LE(compressed.length, 18);
    localHeader.writeUInt32LE(uncompressed.length, 22);
    localHeader.writeUInt16LE(nameBuf.length, 26);
    localHeader.writeUInt16LE(0, 28);

    localParts.push(localHeader, nameBuf, compressed);

    const centralHeader = Buffer.alloc(46);
    centralHeader.writeUInt32LE(0x02014b50, 0);
    centralHeader.writeUInt16LE(20, 4);
    centralHeader.writeUInt16LE(20, 6);
    centralHeader.writeUInt16LE(0x0800, 8);
    centralHeader.writeUInt16LE(method, 10);
    centralHeader.writeUInt16LE(0, 12);
    centralHeader.writeUInt16LE(0, 14);
    centralHeader.writeUInt32LE(checksum, 16);
    centralHeader.writeUInt32LE(compressed.length, 20);
    centralHeader.writeUInt32LE(uncompressed.length, 24);
    centralHeader.writeUInt16LE(nameBuf.length, 28);
    centralHeader.writeUInt16LE(0, 30);
    centralHeader.writeUInt16LE(0, 32);
    centralHeader.writeUInt16LE(0, 34);
    centralHeader.writeUInt16LE(0, 36);
    centralHeader.writeUInt32LE(0, 38);
    centralHeader.writeUInt32LE(offset, 42);

    centralParts.push(centralHeader, nameBuf);
    offset += localHeader.length + nameBuf.length + compressed.length;
  }

  const centralBuf = Buffer.concat(centralParts);
  const eocd = Buffer.alloc(22);
  eocd.writeUInt32LE(0x06054b50, 0);
  eocd.writeUInt16LE(0, 4);
  eocd.writeUInt16LE(0, 6);
  eocd.writeUInt16LE(files.length, 8);
  eocd.writeUInt16LE(files.length, 10);
  eocd.writeUInt32LE(centralBuf.length, 12);
  eocd.writeUInt32LE(offset, 16);
  eocd.writeUInt16LE(0, 20);

  writeFileSync(destinationPath, Buffer.concat([...localParts, centralBuf, eocd]));
}

// ---------------------------------------------------------------------------
// Version parsing & release-intent gate
// ---------------------------------------------------------------------------

export function parseFourPartVersion(versionText) {
  const m = /^(\d+)\.(\d+)\.(\d+)\.(\d+)$/.exec(String(versionText ?? '').trim());
  if (!m) return null;
  const parts = m.slice(1).map(n => Number.parseInt(n, 10));
  if (parts.some(n => !Number.isInteger(n) || n < 0 || n > 65535)) {
    return null;
  }
  return parts;
}

export function compareVersions(left, right) {
  const a = parseFourPartVersion(left);
  const b = parseFourPartVersion(right);
  if (!a || !b) {
    throw new Error(`Cannot compare non-4-part versions '${left}' and '${right}'.`);
  }
  for (let i = 0; i < 4; i++) {
    if (a[i] !== b[i]) return a[i] - b[i];
  }
  return 0;
}

export function parseBool(value) {
  return String(value ?? '').trim().toLowerCase() === 'true';
}

export function evaluateStoreSubmissionGate({
  eventName,
  ref,
  isPrerelease,
  isLatestStable,
  submitToStore,
}) {
  const ev = String(eventName ?? '').trim();
  const gitRef = String(ref ?? '').trim();
  const prerelease = typeof isPrerelease === 'boolean' ? isPrerelease : parseBool(isPrerelease);
  const latestStable = typeof isLatestStable === 'boolean' ? isLatestStable : parseBool(isLatestStable);
  const explicitManualSubmit = typeof submitToStore === 'boolean' ? submitToStore : parseBool(submitToStore);

  if (ev === 'pull_request' || ev === 'pull_request_target') {
    return { shouldSubmit: false, reason: 'pull-request' };
  }
  if (!gitRef.startsWith('refs/tags/v')) {
    return { shouldSubmit: false, reason: 'not-a-release-tag' };
  }
  if (prerelease) {
    return { shouldSubmit: false, reason: 'prerelease-tag' };
  }
  if (ev === 'workflow_dispatch') {
    if (!explicitManualSubmit) {
      return { shouldSubmit: false, reason: 'manual-run-opt-in-required' };
    }
    return { shouldSubmit: true, reason: 'manual-explicit-submit' };
  }
  if (ev === 'push') {
    if (!latestStable) {
      return { shouldSubmit: false, reason: 'historical-stable-tag' };
    }
    return { shouldSubmit: true, reason: 'latest-stable-tag-push' };
  }
  return { shouldSubmit: false, reason: 'unsupported-event' };
}

// ---------------------------------------------------------------------------
// Secret & SAS redaction
// ---------------------------------------------------------------------------

export function redactSensitiveText(text, secrets = []) {
  let out = String(text ?? '');
  for (const secret of secrets) {
    if (typeof secret === 'string' && secret.length > 0) {
      out = out.split(secret).join('[REDACTED]');
    }
  }
  out = out.replace(/([?&](?:sig|se|sv|sp|sr|st|spr|skoid|sktid|skt|ske|sks|skv|client_secret|access_token)=)[^&\s"'<>]+/gi, '$1[REDACTED]');
  out = out.replace(/(Bearer\s+)[A-Za-z0-9._~+/=-]+/gi, '$1[REDACTED]');
  return out;
}

// ---------------------------------------------------------------------------
// Entra ID OAuth2 client_credentials token provider with auto-refresh
// ---------------------------------------------------------------------------

export function createTokenProvider({
  tenantId,
  clientId,
  clientSecret,
  fetchImpl = fetch,
  tokenEndpointBase = TOKEN_ENDPOINT_BASE_DEFAULT,
  nowMs = () => Date.now(),
}) {
  const tenant = String(tenantId ?? '').trim();
  const client = String(clientId ?? '').trim();
  const secret = String(clientSecret ?? '').trim();
  if (!tenant || !client || !secret) {
    throw new Error('Missing Partner Center Entra ID credentials (MSSTORE_TENANT_ID, MSSTORE_CLIENT_ID, MSSTORE_CLIENT_SECRET).');
  }
  if (!/^[A-Za-z0-9.-]+$/.test(tenant)) {
    throw new Error('MSSTORE_TENANT_ID contains invalid characters.');
  }

  let cachedToken = null;
  let expiresAtMs = 0;

  return {
    getSecrets: () => [secret, ...(cachedToken ? [cachedToken] : [])],
    async getAccessToken(forceRefresh = false) {
      if (!forceRefresh && cachedToken && nowMs() < expiresAtMs) {
        return cachedToken;
      }

      const url = `${tokenEndpointBase.replace(/\/+$/, '')}/${encodeURIComponent(tenant)}/oauth2/token`;
      const form = new URLSearchParams({
        grant_type: 'client_credentials',
        client_id: client,
        client_secret: secret,
        resource: STORE_API_RESOURCE,
      });

      const response = await fetchImpl(url, {
        method: 'POST',
        headers: { 'Content-Type': 'application/x-www-form-urlencoded; charset=utf-8' },
        body: form.toString(),
      });

      if (!response.ok) {
        const rawErr = await response.text().catch(() => '');
        throw new Error(redactSensitiveText(`Entra ID token request failed with HTTP ${response.status}: ${rawErr}`, [secret]));
      }

      const payload = await response.json();
      const token = typeof payload?.access_token === 'string' ? payload.access_token : '';
      if (!token || /[\r\n]/.test(token)) {
        throw new Error('Entra ID token response did not include a valid access_token.');
      }

      const expiresInSec = Number(payload?.expires_in ?? 3600);
      const safeTtlMs = Math.max(60, (Number.isFinite(expiresInSec) ? expiresInSec : 3600) - 300) * 1000;
      cachedToken = token;
      expiresAtMs = nowMs() + safeTtlMs;
      return token;
    },
  };
}

// ---------------------------------------------------------------------------
// Partner Center Submission merge logic
// ---------------------------------------------------------------------------

function normalizePathKey(p) {
  return String(p ?? '').replace(/\\/g, '/').replace(/^\/+/, '').toLowerCase();
}

function findLocaleKey(obj, targetLocale) {
  if (!obj || typeof obj !== 'object') return null;
  const want = String(targetLocale).toLowerCase();
  for (const key of Object.keys(obj)) {
    if (key.toLowerCase() === want) return key;
  }
  return null;
}

export function mergeSubmissionPayload({
  clonedSubmission,
  msixuploadFileName,
  deltaSubmissionApi = null,
}) {
  if (!clonedSubmission || typeof clonedSubmission !== 'object') {
    throw new Error('clonedSubmission must be an object.');
  }
  if (!msixuploadFileName || typeof msixuploadFileName !== 'string') {
    throw new Error('msixuploadFileName is required.');
  }

  const merged = structuredClone(clonedSubmission);
  // Pricing is deliberately untouched for Pricing Version 2 compatibility.
  merged.targetPublishMode = 'Manual';

  const requiredListingFiles = new Set();

  // Replace packages: mark all existing packages PendingDelete and append the new .msixupload.
  const existingPackages = Array.isArray(merged.applicationPackages) ? merged.applicationPackages : [];
  for (const pkg of existingPackages) {
    pkg.fileStatus = 'PendingDelete';
  }
  existingPackages.push({
    fileName: msixuploadFileName,
    fileStatus: 'PendingUpload',
  });
  merged.applicationPackages = existingPackages;

  if (deltaSubmissionApi && typeof deltaSubmissionApi === 'object') {
    if (typeof deltaSubmissionApi.applicationCategory === 'string') {
      merged.applicationCategory = deltaSubmissionApi.applicationCategory;
    }
    if (typeof deltaSubmissionApi.notesForCertification === 'string') {
      merged.notesForCertification = deltaSubmissionApi.notesForCertification;
    }

    if (deltaSubmissionApi.listings && typeof deltaSubmissionApi.listings === 'object') {
      merged.listings = merged.listings && typeof merged.listings === 'object' ? merged.listings : {};
      for (const [deltaLocale, deltaListingObj] of Object.entries(deltaSubmissionApi.listings)) {
        const serverLocaleKey = findLocaleKey(merged.listings, deltaLocale) ?? deltaLocale.toLowerCase();
        if (!merged.listings[serverLocaleKey] || typeof merged.listings[serverLocaleKey] !== 'object') {
          merged.listings[serverLocaleKey] = { baseListing: {} };
        }
        const targetListing = merged.listings[serverLocaleKey];
        targetListing.baseListing = targetListing.baseListing && typeof targetListing.baseListing === 'object'
          ? targetListing.baseListing
          : {};

        const deltaBase = deltaListingObj?.baseListing;
        if (deltaBase && typeof deltaBase === 'object') {
          for (const [field, value] of Object.entries(deltaBase)) {
            if (field === 'images') continue;
            targetListing.baseListing[field] = structuredClone(value);
          }

          if (Array.isArray(deltaBase.images)) {
            const existingImages = Array.isArray(targetListing.baseListing.images)
              ? targetListing.baseListing.images
              : [];

            for (const deltaImg of deltaBase.images) {
              const targetKey = normalizePathKey(deltaImg.fileName);
              const targetLeaf = basename(targetKey);
              const match = existingImages.find(img =>
                img.fileStatus !== 'PendingDelete' && (
                  normalizePathKey(img.fileName) === targetKey ||
                  (basename(normalizePathKey(img.fileName)) === targetLeaf &&
                    String(img.imageType ?? '').toLowerCase() === String(deltaImg.imageType ?? '').toLowerCase())
                ));

              if (deltaImg.fileStatus === 'PendingDelete') {
                if (match) {
                  match.fileStatus = 'PendingDelete';
                }
              } else if (deltaImg.fileStatus === 'Uploaded') {
                if (match && deltaImg.description !== undefined) {
                  match.description = deltaImg.description;
                }
              } else if (deltaImg.fileStatus === 'PendingUpload') {
                if (match) {
                  match.fileStatus = 'PendingDelete';
                }
                existingImages.push({
                  fileName: deltaImg.fileName,
                  fileStatus: 'PendingUpload',
                  imageType: deltaImg.imageType,
                  ...(deltaImg.description !== undefined ? { description: deltaImg.description } : {}),
                });
                requiredListingFiles.add(String(deltaImg.fileName).replace(/\\/g, '/'));
              }
            }

            targetListing.baseListing.images = existingImages;
          }
        }
      }
    }

    if (Array.isArray(deltaSubmissionApi.trailers) && deltaSubmissionApi.trailers.length > 0) {
      const existingTrailers = Array.isArray(merged.trailers) ? merged.trailers : [];
      for (const deltaTrailer of deltaSubmissionApi.trailers) {
        const videoKey = normalizePathKey(deltaTrailer.videoFileName);
        let serverTrailer = existingTrailers.find(t => normalizePathKey(t.videoFileName) === videoKey);
        if (!serverTrailer) {
          serverTrailer = {
            videoFileName: deltaTrailer.videoFileName,
            trailerAssets: {},
          };
          existingTrailers.push(serverTrailer);
        }

        const vidStatus = deltaTrailer.videoFileStatus ?? deltaTrailer.videoStatus;
        if (vidStatus === 'PendingUpload' || !serverTrailer.id) {
          requiredListingFiles.add(String(deltaTrailer.videoFileName).replace(/\\/g, '/'));
        }

        serverTrailer.trailerAssets = serverTrailer.trailerAssets && typeof serverTrailer.trailerAssets === 'object'
          ? serverTrailer.trailerAssets
          : {};

        if (deltaTrailer.trailerAssets && typeof deltaTrailer.trailerAssets === 'object') {
          for (const [locale, assetObj] of Object.entries(deltaTrailer.trailerAssets)) {
            const serverLocale = findLocaleKey(serverTrailer.trailerAssets, locale) ?? locale.toLowerCase();
            const existingAsset = serverTrailer.trailerAssets[serverLocale] ?? {};
            const updatedAsset = {
              ...existingAsset,
              ...(assetObj.title !== undefined ? { title: assetObj.title } : {}),
            };
            if (Array.isArray(assetObj.imageList)) {
              updatedAsset.imageList = assetObj.imageList.map(img => {
                if (img.fileName && img.fileStatus !== 'Uploaded') {
                  requiredListingFiles.add(String(img.fileName).replace(/\\/g, '/'));
                }
                return structuredClone(img);
              });
            }
            if (Array.isArray(assetObj.closedCaptions)) {
              updatedAsset.closedCaptions = assetObj.closedCaptions.map(cc => {
                if (cc.fileName && cc.fileStatus !== 'Uploaded') {
                  requiredListingFiles.add(String(cc.fileName).replace(/\\/g, '/'));
                }
                return structuredClone(cc);
              });
            }
            serverTrailer.trailerAssets[serverLocale] = updatedAsset;
          }
        }
      }
      merged.trailers = existingTrailers;
    }
  }

  return {
    payload: merged,
    requiredListingFiles: [...requiredListingFiles].sort(),
  };
}

// ---------------------------------------------------------------------------
// HTTP helpers & Azure Blob SAS upload
// ---------------------------------------------------------------------------

function defaultSleep(ms) {
  return new Promise(resolvePromise => setTimeout(resolvePromise, ms));
}

async function fetchWithRetry(url, options, {
  fetchImpl = fetch,
  maxRetries = 3,
  retryDelayMs = 1000,
  sleepImpl = defaultSleep,
  secrets = [],
  retryable = false,
} = {}) {
  let attempt = 0;
  while (true) {
    attempt++;
    const response = await fetchImpl(url, options);
    if (response.ok) {
      return response;
    }
    if (retryable && RETRYABLE_HTTP_STATUSES.has(response.status) && attempt <= maxRetries) {
      await sleepImpl(retryDelayMs * (2 ** (attempt - 1)));
      continue;
    }
    const rawBody = await response.text().catch(() => '');
    throw new Error(redactSensitiveText(
      `HTTP ${response.status} from ${options?.method ?? 'GET'} ${url}: ${rawBody}`,
      secrets,
    ));
  }
}

export async function uploadZipToBlobSas({
  sasUrl,
  zipPath,
  fetchImpl = fetch,
  singlePutMaxBytes = 64 * 1024 * 1024,
  blockSizeBytes = 4 * 1024 * 1024,
  sleepImpl = defaultSleep,
  secrets = [],
}) {
  const size = statSync(zipPath).size;
  if (size <= singlePutMaxBytes) {
    const body = readFileSync(zipPath);
    await fetchWithRetry(sasUrl, {
      method: 'PUT',
      headers: {
        'x-ms-blob-type': 'BlockBlob',
        'Content-Type': 'application/zip',
        'Content-Length': String(body.length),
      },
      body,
    }, { fetchImpl, retryable: true, sleepImpl, secrets });
    return { mode: 'single-put', bytes: size, blocks: 1 };
  }

  const sep = sasUrl.includes('?') ? '&' : '?';
  const blockIds = [];
  const handle = await open(zipPath, 'r');
  try {
    let position = 0;
    let index = 0;
    while (position < size) {
      const length = Math.min(blockSizeBytes, size - position);
      const chunk = Buffer.allocUnsafe(length);
      const { bytesRead } = await handle.read(chunk, 0, length, position);
      const slice = bytesRead === length ? chunk : chunk.subarray(0, bytesRead);
      const blockId = Buffer.from(`blk-${String(index).padStart(6, '0')}`, 'utf8').toString('base64');
      blockIds.push(blockId);

      const blockUrl = `${sasUrl}${sep}comp=block&blockid=${encodeURIComponent(blockId)}`;
      await fetchWithRetry(blockUrl, {
        method: 'PUT',
        headers: {
          'Content-Type': 'application/octet-stream',
          'Content-Length': String(slice.length),
        },
        body: slice,
      }, { fetchImpl, retryable: true, sleepImpl, secrets });

      position += bytesRead;
      index++;
    }
  } finally {
    await handle.close();
  }

  const xmlBody = `<?xml version="1.0" encoding="utf-8"?><BlockList>${
    blockIds.map(id => `<Latest>${id}</Latest>`).join('')
  }</BlockList>`;
  const commitUrl = `${sasUrl}${sep}comp=blocklist`;
  await fetchWithRetry(commitUrl, {
    method: 'PUT',
    headers: {
      'Content-Type': 'application/xml; charset=utf-8',
      'x-ms-blob-content-type': 'application/zip',
    },
    body: xmlBody,
  }, { fetchImpl, retryable: true, sleepImpl, secrets });

  return { mode: 'block-list', bytes: size, blocks: blockIds.length };
}

// ---------------------------------------------------------------------------
// Commit ingestion polling
// ---------------------------------------------------------------------------

function formatStatusDetails(statusDetails) {
  if (!statusDetails || typeof statusDetails !== 'object') return '';
  const parts = [];
  if (Array.isArray(statusDetails.errors) && statusDetails.errors.length > 0) {
    parts.push('Errors: ' + statusDetails.errors.map(e => `${e.code ?? 'Error'}: ${e.details ?? JSON.stringify(e)}`).join('; '));
  }
  if (Array.isArray(statusDetails.warnings) && statusDetails.warnings.length > 0) {
    parts.push('Warnings: ' + statusDetails.warnings.map(w => `${w.code ?? 'Warning'}: ${w.details ?? JSON.stringify(w)}`).join('; '));
  }
  return parts.join(' | ');
}

export async function pollCommitStatus({
  fetchStatus,
  submissionId,
  intervalMs = 15000,
  timeoutMs = 15 * 60 * 1000,
  sleepImpl = defaultSleep,
  nowMs = () => Date.now(),
}) {
  const deadline = nowMs() + timeoutMs;
  while (true) {
    const statusObj = await fetchStatus(submissionId);
    const status = String(statusObj?.status ?? '');
    const detailsText = formatStatusDetails(statusObj?.statusDetails);

    if (COMMITTED_SUCCESS_STATUSES.has(status)) {
      return {
        submissionId,
        status,
        warnings: statusObj?.statusDetails?.warnings ?? [],
        detailsText,
      };
    }

    if (TERMINAL_FAILURE_STATUSES.has(status)) {
      throw new Error(`Partner Center submission ${submissionId} failed with status '${status}'. ${detailsText}`.trim());
    }

    if (nowMs() >= deadline) {
      throw new Error(`Timed out waiting for Partner Center submission ${submissionId} to leave '${status || 'unknown'}'. ${detailsText}`.trim());
    }

    await sleepImpl(intervalMs);
  }
}

// ---------------------------------------------------------------------------
// Orchestrator
// ---------------------------------------------------------------------------

export function readStoreProductId(listingJsonPath, overrideAppId = '') {
  const listing = JSON.parse(readFileSync(listingJsonPath, 'utf8'));
  const listingProductId = String(listing?.product?.storeProductId ?? '').trim();
  if (!listingProductId) {
    throw new Error(`storeProductId is missing from ${listingJsonPath}.`);
  }
  const override = String(overrideAppId ?? '').trim();
  if (override && override !== listingProductId) {
    throw new Error(`MSSTORE_APP_ID ('${override}') does not match store/listing.json storeProductId ('${listingProductId}').`);
  }
  return listingProductId;
}

export async function submitToMicrosoftStore({
  listingJsonPath,
  msixuploadPath,
  storeListingZipPath,
  packageVersion,
  overrideAppId = '',
  tenantId = '',
  clientId = '',
  clientSecret = '',
  replacePendingStoreDraft = false,
  dryRun = false,
  allowVersionEqualForTest = false,
  apiBaseUrl = STORE_API_BASE_DEFAULT,
  tokenEndpointBase = TOKEN_ENDPOINT_BASE_DEFAULT,
  fetchImpl = fetch,
  pollIntervalMs = 15000,
  pollTimeoutMs = 15 * 60 * 1000,
  singlePutMaxBytes = 64 * 1024 * 1024,
  blockSizeBytes = 4 * 1024 * 1024,
  sleepImpl = defaultSleep,
  nowMs = () => Date.now(),
  log = message => console.log(message),
}) {
  const appId = readStoreProductId(listingJsonPath, overrideAppId);
  if (!parseFourPartVersion(packageVersion)) {
    throw new Error(`Invalid packageVersion '${packageVersion}'.`);
  }
  if (!msixuploadPath || !existsSync(msixuploadPath)) {
    throw new Error(`MSIX upload package not found: '${msixuploadPath}'.`);
  }
  if (!storeListingZipPath || !existsSync(storeListingZipPath)) {
    throw new Error(`Store listing bundle not found: '${storeListingZipPath}'.`);
  }

  const listingEntries = readZipEntries(storeListingZipPath);
  const deltaRaw = listingEntries.get('submission-api.json');
  const deltaSubmissionApi = deltaRaw ? JSON.parse(deltaRaw.toString('utf8')) : null;
  const msixuploadFileName = basename(msixuploadPath);

  if (dryRun) {
    const preview = mergeSubmissionPayload({
      clonedSubmission: {
        pricing: { trialPeriod: 'NoFreeTrial', marketSpecificPricings: {} },
        applicationPackages: [],
        listings: { 'en-us': { baseListing: { images: [] } } },
      },
      msixuploadFileName,
      deltaSubmissionApi,
    });
    for (const reqFile of preview.requiredListingFiles) {
      if (!listingEntries.has(reqFile)) {
        throw new Error(`Delta submission-api.json references '${reqFile}', which is missing from ${storeListingZipPath}.`);
      }
    }
    log(`Dry-run OK: appId=${appId}, version=${packageVersion}, uploadFiles=${1 + preview.requiredListingFiles.length}.`);
    return {
      mode: 'dry-run',
      appId,
      packageVersion,
      msixuploadFileName,
      uploadFiles: [msixuploadFileName, ...preview.requiredListingFiles],
      payload: preview.payload,
    };
  }

  const tokenProvider = createTokenProvider({
    tenantId,
    clientId,
    clientSecret,
    fetchImpl,
    tokenEndpointBase,
    nowMs,
  });

  const base = apiBaseUrl.replace(/\/+$/, '');
  async function apiJson(method, path, bodyObj = undefined, retryable = false) {
    const token = await tokenProvider.getAccessToken();
    const headers = {
      Authorization: `Bearer ${token}`,
      Accept: 'application/json',
      ...(bodyObj !== undefined ? { 'Content-Type': 'application/json; charset=utf-8' } : {}),
    };
    const response = await fetchWithRetry(`${base}${path}`, {
      method,
      headers,
      ...(bodyObj !== undefined ? { body: JSON.stringify(bodyObj) } : {}),
    }, {
      fetchImpl,
      retryable,
      sleepImpl,
      secrets: tokenProvider.getSecrets(),
    });
    const text = await response.text();
    return text ? JSON.parse(text) : null;
  }

  const fetchSubmission = id => apiJson('GET', `/applications/${encodeURIComponent(appId)}/submissions/${encodeURIComponent(id)}`, undefined, true);
  const fetchStatus = id => apiJson('GET', `/applications/${encodeURIComponent(appId)}/submissions/${encodeURIComponent(id)}/status`, undefined, true);

  // Step 1: Inspect app, version regression guard, and pending submission.
  const appData = await apiJson('GET', `/applications/${encodeURIComponent(appId)}`, undefined, true);

  const lastPublishedId = appData?.lastPublishedApplicationSubmission?.id;
  if (lastPublishedId && !allowVersionEqualForTest) {
    const lastSub = await fetchSubmission(lastPublishedId);
    const activeVersions = (lastSub?.applicationPackages ?? [])
      .filter(p => p.fileStatus !== 'PendingDelete' && parseFourPartVersion(p.version))
      .map(p => p.version);
    for (const publishedVer of activeVersions) {
      if (compareVersions(packageVersion, publishedVer) <= 0) {
        throw new Error(`Package version ${packageVersion} is not newer than already-published Partner Center version ${publishedVer} (submission ${lastPublishedId}).`);
      }
    }
  }

  const pendingId = appData?.pendingApplicationSubmission?.id;
  if (pendingId) {
    const [pendingSub, pendingStatusObj] = await Promise.all([
      fetchSubmission(pendingId),
      fetchStatus(pendingId),
    ]);
    const pendingStatus = String(pendingStatusObj?.status ?? pendingSub?.status ?? '');
    const pendingVersions = (pendingSub?.applicationPackages ?? [])
      .filter(p => p.fileStatus !== 'PendingDelete' && p.version)
      .map(p => p.version);

    const hasMatchingVersion = pendingVersions.includes(packageVersion);
    if (hasMatchingVersion && (pendingStatus === 'CommitStarted' || COMMITTED_SUCCESS_STATUSES.has(pendingStatus))) {
      let finalStatus = pendingStatus;
      if (pendingStatus === 'CommitStarted') {
        const polled = await pollCommitStatus({
          fetchStatus,
          submissionId: pendingId,
          intervalMs: pollIntervalMs,
          timeoutMs: pollTimeoutMs,
          sleepImpl,
          nowMs,
        });
        finalStatus = polled.status;
      }
      log(`Partner Center submission ${pendingId} already contains version ${packageVersion} (status: ${finalStatus}); skipping duplicate submission.`);
      return {
        mode: 'already-submitted',
        appId,
        submissionId: pendingId,
        status: finalStatus,
        partnerCenterUrl: `https://partner.microsoft.com/dashboard/products/${appId}/submissions/${pendingId}`,
      };
    }

    if (REPLACEABLE_DRAFT_STATUSES.has(pendingStatus) && replacePendingStoreDraft) {
      log(`Deleting existing ${pendingStatus} draft submission ${pendingId} (replacePendingStoreDraft=true)...`);
      await apiJson('DELETE', `/applications/${encodeURIComponent(appId)}/submissions/${encodeURIComponent(pendingId)}`);
    } else {
      const hint = REPLACEABLE_DRAFT_STATUSES.has(pendingStatus)
        ? 'Re-run with replace_pending_store_draft=true to delete this uncommitted/failed draft, or resolve it in Partner Center.'
        : 'In-flight or committed submissions are never auto-deleted; publish or resolve it in Partner Center first.';
      throw new Error(
        `Partner Center already has pending submission ${pendingId} (status: ${pendingStatus}, packages: [${pendingVersions.join(', ')}]). ${hint}`,
      );
    }
  }

  // Step 2: Create new submission (clones last published submission).
  const created = await apiJson('POST', `/applications/${encodeURIComponent(appId)}/submissions`);
  const submissionId = String(created?.id ?? '');
  const fileUploadUrl = String(created?.fileUploadUrl ?? '');
  if (!submissionId || !fileUploadUrl) {
    throw new Error('Partner Center POST /submissions did not return id and fileUploadUrl.');
  }

  // Step 3: Merge package + delta listing payload and build upload ZIP.
  const { payload: mergedPayload, requiredListingFiles } = mergeSubmissionPayload({
    clonedSubmission: created,
    msixuploadFileName,
    deltaSubmissionApi,
  });

  const zipFiles = [
    { name: msixuploadFileName, data: readFileSync(msixuploadPath), compress: false },
  ];
  for (const relPath of requiredListingFiles) {
    const fileBytes = listingEntries.get(relPath);
    if (!fileBytes) {
      throw new Error(`Delta submission-api.json references '${relPath}', which is missing from ${storeListingZipPath}.`);
    }
    zipFiles.push({ name: relPath, data: fileBytes });
  }

  const workDir = mkdtempSync(join(tmpdir(), 'wlr-store-submit-'));
  const uploadZipPath = join(workDir, `submission-${submissionId}.zip`);
  try {
    writeZipFile(uploadZipPath, zipFiles);
    const uploadInfo = await uploadZipToBlobSas({
      sasUrl: fileUploadUrl,
      zipPath: uploadZipPath,
      fetchImpl,
      singlePutMaxBytes,
      blockSizeBytes,
      sleepImpl,
      secrets: tokenProvider.getSecrets(),
    });
    log(`Uploaded submission archive (${uploadInfo.bytes} bytes, ${uploadInfo.mode}, ${zipFiles.length} file(s)) for submission ${submissionId}.`);
  } finally {
    rmSync(workDir, { recursive: true, force: true });
  }

  // Step 4: PUT merged submission JSON.
  await apiJson('PUT', `/applications/${encodeURIComponent(appId)}/submissions/${encodeURIComponent(submissionId)}`, mergedPayload);

  // Step 5: Commit submission.
  await apiJson('POST', `/applications/${encodeURIComponent(appId)}/submissions/${encodeURIComponent(submissionId)}/commit`);

  // Step 6: Poll /status until ingestion leaves CommitStarted.
  const polled = await pollCommitStatus({
    fetchStatus,
    submissionId,
    intervalMs: pollIntervalMs,
    timeoutMs: pollTimeoutMs,
    sleepImpl,
    nowMs,
  });

  const partnerCenterUrl = `https://partner.microsoft.com/dashboard/products/${appId}/submissions/${submissionId}`;
  log(`Partner Center submission ${submissionId} committed (targetPublishMode=Manual, status=${polled.status}). Review/Publish: ${partnerCenterUrl}`);
  if (polled.detailsText) {
    log(`Partner Center status details: ${polled.detailsText}`);
  }

  return {
    mode: 'submitted',
    appId,
    submissionId,
    status: polled.status,
    partnerCenterUrl,
    uploadFiles: zipFiles.map(f => f.name),
  };
}

// ---------------------------------------------------------------------------
// CLI entry point (GitHub Actions compatible)
// ---------------------------------------------------------------------------

async function main() {
  const args = process.argv.slice(2);
  const evaluateGateOnly = args.includes('--evaluate-gate');
  const dryRun = args.includes('--dry-run');

  const gate = evaluateStoreSubmissionGate({
    eventName: process.env.GITHUB_EVENT_NAME,
    ref: process.env.RELEASE_GIT_REF || process.env.GITHUB_REF,
    isPrerelease: process.env.IS_PRERELEASE,
    isLatestStable: process.env.IS_LATEST_STABLE,
    submitToStore: process.env.SUBMIT_TO_STORE,
  });

  if (evaluateGateOnly) {
    console.log(`Store submission gate: shouldSubmit=${gate.shouldSubmit} (reason=${gate.reason}).`);
    if (process.env.GITHUB_OUTPUT) {
      appendFileSync(process.env.GITHUB_OUTPUT, `should_submit=${gate.shouldSubmit ? 'true' : 'false'}\nreason=${gate.reason}\n`, 'utf8');
    }
    return;
  }

  if (!dryRun && !gate.shouldSubmit) {
    console.log(`Skipping Microsoft Store submission (reason=${gate.reason}).`);
    return;
  }

  await submitToMicrosoftStore({
    listingJsonPath: resolve(process.env.STORE_LISTING_JSON || 'store/listing.json'),
    msixuploadPath: process.env.RELEASE_MSIXUPLOAD,
    storeListingZipPath: process.env.RELEASE_STORE_LISTING_ZIP,
    packageVersion: process.env.APP_PACKAGE_VERSION,
    overrideAppId: process.env.MSSTORE_APP_ID,
    tenantId: process.env.MSSTORE_TENANT_ID,
    clientId: process.env.MSSTORE_CLIENT_ID,
    clientSecret: process.env.MSSTORE_CLIENT_SECRET,
    replacePendingStoreDraft: parseBool(process.env.REPLACE_PENDING_STORE_DRAFT),
    dryRun,
  });
}

if (process.argv[1] && fileURLToPath(import.meta.url) === resolve(process.argv[1])) {
  main().catch(err => {
    const safeMessage = redactSensitiveText(err?.message ?? String(err), [
      process.env.MSSTORE_CLIENT_SECRET ?? '',
    ]);
    console.error(`Error: ${safeMessage}`);
    process.exit(1);
  });
}
