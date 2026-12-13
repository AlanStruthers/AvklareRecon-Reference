import { createHash } from 'node:crypto';
import { Agent, request } from 'node:https';
import { TextDecoder } from 'node:util';

export const endpoint = 'https://s.altnet.rippletest.net:51234/';
export const faucetEndpoint = 'https://faucet.altnet.rippletest.net/accounts';
export const limits = Object.freeze({ readsPerStage: 12, bytesPerStage: 2 * 1024 * 1024,
  submitResponseBytes: 64 * 1024, runMilliseconds: 120_000, requestMilliseconds: 8_000,
  minimumObservationMilliseconds: 15_000, observationPolls: 3, observationIntervalMilliseconds: 1800,
  freshHeadSeconds: 60, clockSkewSeconds: 10, receiptAgeMilliseconds: 60 * 60 * 1000 });
const readMethods = new Set(['server_info', 'server_state', 'ledger', 'account_info', 'fee', 'tx']);

export function parseJson(bytes, reviver) {
  const json = new TextDecoder('utf-8', { fatal: true }).decode(bytes);
  const result = JSON.parse(json, reviver);
  const stack = [];
  for (const match of json.matchAll(/"(?:[^"\\]|\\.)*"|[{}\[\]]/gs)) {
    const [token] = match;
    if (token === '{') stack.push(new Set());
    else if (token === '[') stack.push(null);
    else if (token === '}' || token === ']') stack.pop();
    else if (stack.at(-1) && /^\s*:/.test(json.slice(match.index + token.length))) {
      const key = JSON.parse(token);
      if (stack.at(-1).has(key)) throw new Error('DuplicateJsonKey');
      stack.at(-1).add(key);
    }
  }
  return result;
}

// One direct TLS request. A private agent avoids the global environment-proxy agent.
function postPinned(url, body, cap, signal, dispatch) {
  return new Promise((resolve, reject) => {
    const agent = new Agent({ keepAlive: false });
    const req = dispatch(url, {
      method: 'POST', agent, rejectUnauthorized: true, signal,
      headers: { 'Content-Type': 'application/json', 'Content-Length': body.length, Accept: 'application/json' },
    }, (res) => {
      const statusAccepted = res.statusCode === 200;
      const contentTypeAccepted = /^application\/json(?:\s*;|$)/i.test(res.headers['content-type'] ?? '');
      const encodingAccepted = !res.headers['content-encoding'] || res.headers['content-encoding'] === 'identity';
      if (!statusAccepted || !contentTypeAccepted || !encodingAccepted) {
        res.destroy();
        const code = !statusAccepted ? 'HttpStatusRefused' :
          !contentTypeAccepted ? 'HttpContentTypeRefused' : 'HttpContentEncodingRefused';
        reject(new QualificationRejection(code, 'HttpResponseRefused'));
        return;
      }
      const chunks = [];
      let size = 0;
      res.on('error', reject);
      res.on('data', (chunk) => {
        size += chunk.length;
        if (size > cap) {
          res.destroy();
          reject(new QualificationRejection('ResponseTooLarge'));
        } else chunks.push(chunk);
      });
      res.on('end', () => {
        if (size > cap) reject(new QualificationRejection('ResponseTooLarge'));
        else if (!res.complete) reject(new QualificationRejection('IncompleteResponse'));
        else resolve(Buffer.concat(chunks, size));
      });
      res.on('close', () => {
        if (!res.complete) reject(new QualificationRejection('IncompleteResponse'));
      });
    });
    req.on('error', reject);
    req.on('close', () => agent.destroy());
    req.end(body);
  });
}

export function postOnce(body, cap, signal, dispatch = request) {
  return postPinned(endpoint, body, cap, signal, dispatch);
}

export function postFaucetOnce(body, cap, signal, dispatch = request) {
  return postPinned(faucetEndpoint, body, cap, signal, dispatch);
}

export const sha256 = (bytes) => createHash('sha256').update(bytes).digest('hex');

export function fieldType(value) {
  if (value === undefined) return 'missing';
  if (value === null) return 'null';
  if (Array.isArray(value)) return 'array';
  return typeof value;
}

export class QualificationRejection extends Error {
  constructor(code, message = code) {
    super(message);
    this.code = code;
  }
}

export const qualificationCode = (error) => error instanceof QualificationRejection
  ? error.code : 'QualificationCheckFailed';

const legacyFeeIntegers = new Set(['ReserveBase', 'ReserveIncrement', 'ReferenceFeeUnits']);

function readFeeIntegerToken(field, value, token) {
  // Check the JSON token before accepting a Number that may have rounded to an integer.
  if (this.LedgerEntryType === 'FeeSettings' && legacyFeeIntegers.has(field) && typeof value === 'number' &&
      !/^(0|[1-9][0-9]*)$/.test(token?.source ?? ''))
    return NaN;
  return value;
}

function session({ send, record, signal, submissionLimit }, profile, methods, isAccountAbsent) {
  if (typeof send !== 'function') throw new Error('ExplicitTransportRequired');
  const deadline = performance.now() + profile.runMilliseconds;
  let submissions = 0;
  const remainingMs = () => Math.floor(deadline - performance.now());
  function stage(label, maySubmit = false, readLimit = profile.readsPerStage, reservedObservationReads = 0) {
    let reads = 0;
    let bytes = 0;
    let stageSubmitted = false;
    async function reject(method, code, diagnostic) {
      await record(method === null ? 'qualification-rejected' : 'rpc-rejected', {
        stage: label, method, code, diagnostic,
      });
      throw new QualificationRejection(code);
    }
    async function call(method, params) {
      const left = remainingMs();
      if (signal?.aborted) throw new QualificationRejection('RpcInterrupted', 'RpcBudgetClosed');
      if (left <= 0) throw new QualificationRejection('RpcTimeBudgetClosed', 'RpcBudgetClosed');
      const remainingBytes = profile.bytesPerStage - bytes;
      if (remainingBytes <= 0) throw new QualificationRejection('RpcByteBudgetClosed', 'RpcBudgetClosed');
      const cap = Math.min(remainingBytes,
        method === 'submit' ? limits.submitResponseBytes : profile.bytesPerStage);
      const timeout = AbortSignal.timeout(Math.min(left, profile.requestMilliseconds));
      const bounded = signal ? AbortSignal.any([signal, timeout]) : timeout;
      const body = Buffer.from(JSON.stringify({ method, params: [{ api_version: 2, ...params }] }));
      let response;
      try {
        if (method === 'submit') submissions++;
        response = await send(body, cap, bounded);
        if (!Buffer.isBuffer(response)) throw new QualificationRejection('RpcResponseTypeRefused');
        if (response.length < 1) throw new QualificationRejection('RpcResponseEmpty');
        if (response.length > cap) throw new QualificationRejection('ResponseTooLarge');
        if (bounded.aborted) throw new QualificationRejection('RpcInterrupted');
      } catch (error) {
        // Charge the entire response allowance when the byte count is unavailable.
        bytes += cap;
        const code = signal?.aborted ? 'RpcInterrupted' : timeout.aborted ? 'RpcRequestTimedOut' :
          error instanceof QualificationRejection ? error.code : 'RpcUnavailable';
        await record('rpc-unavailable', { stage: label, method, requestSha256: sha256(body),
          code: method === 'submit' ? undefined : code });
        throw new QualificationRejection(code, 'RpcUnavailable');
      }
      bytes += response.length;
      await record('rpc', { stage: label, method, requestSha256: sha256(body),
        responseSha256: sha256(response), bytes: response.length });
      let envelope;
      try { envelope = parseJson(response, method === 'ledger_entry' ? readFeeIntegerToken : undefined); }
      catch (error) {
        const code = error.code === 'ERR_ENCODING_INVALID_ENCODED_DATA' ? 'RpcInvalidUtf8' :
          error.message === 'DuplicateJsonKey' ? 'RpcDuplicateJsonKey' : 'RpcInvalidJson';
        return reject(method, code);
      }
      const result = envelope?.result;
      if (!result || typeof result !== 'object' || Array.isArray(result))
        return reject(method, 'RpcShapeRefused', { envelopeType: fieldType(envelope), resultType: fieldType(result) });
      if (method === 'tx' && result.status === 'error' && result.error === 'txnNotFound') return null;
      if (isAccountAbsent && method === 'account_info' && result.status === 'error' && result.error === 'actNotFound')
        return result;
      if (result.status !== 'success' || Object.hasOwn(result, 'error'))
        return reject(method, 'RpcRejected', {
          status: ['success', 'error'].includes(result.status) ? result.status : fieldType(result.status),
          errorMember: Object.hasOwn(result, 'error'),
        });
      return result;
    }

    return {
      reject,
      remainingMs,
      remainingReads: () => readLimit - reads,
      beginObservation() {
        if (!maySubmit || reservedObservationReads === 0) throw new QualificationRejection('ObservationStageRefused');
        readLimit = reads + reservedObservationReads;
        reservedObservationReads = 0;
      },
      read(method, params = {}) {
        if (!methods.has(method)) throw new QualificationRejection('RpcReadMethodRefused', 'ReadBudgetClosed');
        if (reads >= readLimit) throw new QualificationRejection('RpcReadBudgetClosed', 'ReadBudgetClosed');
        reads++;
        return call(method, params);
      },
      submit(blob) {
        if (!maySubmit || reservedObservationReads !== 0 || stageSubmitted || submissions >= submissionLimit)
          throw new Error('SubmitBudgetClosed');
        if (typeof blob !== 'string' || !/^[0-9A-F]{2,2048}$/.test(blob) || blob.length % 2 !== 0)
          throw new Error('SignedBytesRefused');
        stageSubmitted = true;
        return call('submit', { tx_blob: blob, fail_hard: true });
      },
    };
  }
  return { stage, remainingMs, attempts: () => submissions };
}

export const rpcSession = (options) => session(options, limits, readMethods, false);
export const snapshotExecutionRpc = (options) => session(options, limits, new Set([...readMethods, 'ledger_entry']), false);

const qualificationMethods = new Set(['server_info', 'ledger', 'server_state', 'account_info', 'fee']);
export const isQualificationRead = (method) => qualificationMethods.has(method);
function qualificationStage(rpc, label) {
  const { read, reject } = rpc.stage(label);
  return { read, reject };
}

export function readOnlyQualificationStage(options, label = 'requalification') {
  return qualificationStage(session({ ...options, submissionLimit: 0 }, limits, qualificationMethods, false), label);
}

export const snapshotReadLimit = 18;
const snapshotMethods = new Set([...qualificationMethods, 'ledger_entry']);
snapshotMethods.delete('server_state');
export function readOnlySnapshotStage(options, label) {
  const rpc = session({ ...options, submissionLimit: 0 }, { ...limits, readsPerStage: snapshotReadLimit }, snapshotMethods, false);
  return qualificationStage(rpc, label);
}

const fundingMethods = new Set(['server_info', 'ledger', 'account_info', 'account_tx']);
export const fundingReads = (options, profile) => session({ ...options, submissionLimit: 0 },
  profile, fundingMethods, true);
