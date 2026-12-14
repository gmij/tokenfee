/** 站点与汇率版本 API 客户端（经由 Vite 代理或同源 /v1 访问）。 */
import type { CreateSiteRequest } from './siteForm';

export interface CreatedSite {
  siteId: string;
  fxVersionId: string;
  fxRate: string;
}

export interface FxVersion {
  id: string;
  rate: string;
  effectiveFrom: string;
  source: string;
  createdBy: string;
  reason: string;
}

export class ApiError extends Error {
  constructor(message: string) {
    super(message);
    this.name = 'ApiError';
  }
}

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}

function toScalarString(value: unknown): string | null {
  if (typeof value === 'string') {
    return value;
  }
  if (typeof value === 'number' && Number.isFinite(value)) {
    return String(value);
  }
  return null;
}

function toRequiredString(value: unknown): string | null {
  const text = toScalarString(value);
  if (text === null || text.trim() === '') {
    return null;
  }
  return text;
}

async function readJsonSafely(response: Response): Promise<unknown> {
  try {
    return await response.json();
  } catch {
    return undefined;
  }
}

const MAX_DETAIL_LENGTH = 200;

function truncateDetail(text: string): string {
  return text.length > MAX_DETAIL_LENGTH ? `${text.slice(0, MAX_DETAIL_LENGTH - 1)}…` : text;
}

function formatScalarDetail(value: unknown): string | null {
  if (typeof value === 'string') {
    return value.trim() === '' ? null : value;
  }
  if (typeof value === 'number' && Number.isFinite(value)) {
    return String(value);
  }
  if (typeof value === 'boolean') {
    return String(value);
  }
  return null;
}

function stringifyDetailValue(value: unknown): string | null {
  const scalar = formatScalarDetail(value);
  if (scalar !== null) {
    return scalar;
  }
  try {
    const json = JSON.stringify(value);
    return typeof json === 'string' && json !== 'null' && json !== '' ? json : null;
  } catch {
    return null;
  }
}

/** 把 details 渲染为有界的键值摘要，例如 { field: "fxRate" } -> "field=fxRate"。 */
function formatDetails(details: unknown): string | null {
  const scalar = formatScalarDetail(details);
  if (scalar !== null) {
    return truncateDetail(scalar);
  }
  if (details === null || details === undefined) {
    return null;
  }
  let text: string;
  if (Array.isArray(details)) {
    text = details
      .map((item) => stringifyDetailValue(item))
      .filter((item): item is string => item !== null)
      .join(', ');
  } else if (isRecord(details)) {
    const parts: string[] = [];
    for (const [key, value] of Object.entries(details)) {
      const formatted = stringifyDetailValue(value);
      if (formatted !== null) {
        parts.push(`${key}=${formatted}`);
      }
    }
    text = parts.join('; ');
  } else {
    text = stringifyDetailValue(details) ?? '';
  }
  return text.trim() === '' ? null : truncateDetail(text);
}

function nonEmptyString(value: unknown): string | null {
  return typeof value === 'string' && value.trim() !== '' ? value.trim() : null;
}

/**
 * 解析嵌套错误对象 { code, message, details }：
 * - 有 message：直接展示 message，并把 code/details 作为补充信息附后；
 * - 缺 message：以 HTTP 状态为底，附上 code/details 作为降级信息；
 * - 三者都没有：返回 null，交给外层继续兼容其他形态。
 */
function describeNestedError(error: Record<string, unknown>, status: number): string | null {
  const message = nonEmptyString(error.message);
  const code = nonEmptyString(error.code);
  const details = formatDetails(error.details);
  if (message === null && code === null && details === null) {
    return null;
  }
  const meta: string[] = [];
  if (code !== null) {
    meta.push(`错误码：${code}`);
  }
  if (details !== null) {
    meta.push(`详情：${details}`);
  }
  if (message !== null) {
    return meta.length > 0 ? `${message}（${meta.join('；')}）` : message;
  }
  return `请求失败（HTTP ${status}${meta.length > 0 ? `，${meta.join('；')}` : ''}）。`;
}

/**
 * 从错误响应体提取可读信息。
 *
 * 后端真实错误信封为 { "error": { "code", "message", "details" } }。
 * 兼容顺序：字符串响应体 -> 顶层 message -> 顶层 error（字符串或对象）
 * -> 顶层 detail -> 顶层 title -> 通用 HTTP 状态兜底。
 */
export function extractErrorMessage(payload: unknown, status: number): string {
  if (typeof payload === 'string' && payload.trim() !== '') {
    return payload;
  }
  if (isRecord(payload)) {
    const topMessage = nonEmptyString(payload.message);
    if (topMessage !== null) {
      return topMessage;
    }

    const error = payload.error;
    const errorString = nonEmptyString(error);
    if (errorString !== null) {
      return errorString;
    }
    if (isRecord(error)) {
      const nested = describeNestedError(error, status);
      if (nested !== null) {
        return nested;
      }
    }

    for (const key of ['detail', 'title']) {
      const value = nonEmptyString(payload[key]);
      if (value !== null) {
        return value;
      }
    }
  }
  return `请求失败（HTTP ${status}）。`;
}

/** 校验创建站点响应 { siteId, fxVersionId, fxRate }，缺字段时给出可理解的错误。 */
export function parseCreatedSite(payload: unknown): CreatedSite {
  if (!isRecord(payload)) {
    throw new ApiError('站点创建响应格式无效：应为包含 siteId、fxVersionId、fxRate 的 JSON 对象。');
  }
  const siteId = toRequiredString(payload.siteId);
  const fxVersionId = toRequiredString(payload.fxVersionId);
  const fxRateValue = toRequiredString(payload.fxRate);
  const missing: string[] = [];
  if (siteId === null) missing.push('siteId');
  if (fxVersionId === null) missing.push('fxVersionId');
  if (fxRateValue === null) missing.push('fxRate');
  if (missing.length > 0 || siteId === null || fxVersionId === null || fxRateValue === null) {
    throw new ApiError(`站点创建响应缺少必要字段：${missing.join('、')}，请检查后端返回。`);
  }
  return { siteId, fxVersionId, fxRate: fxRateValue };
}

export async function createSite(request: CreateSiteRequest): Promise<CreatedSite> {
  const response = await fetch('/v1/sites', {
    method: 'POST',
    headers: {
      'Content-Type': 'application/json',
      Accept: 'application/json',
    },
    body: JSON.stringify(request),
  });
  const payload = await readJsonSafely(response);
  if (!response.ok) {
    throw new ApiError(extractErrorMessage(payload, response.status));
  }
  return parseCreatedSite(payload);
}

/** 兼容后端返回裸数组或 { items: [...] } / { versions: [...] } / { data: [...] }。 */
export function parseFxVersions(payload: unknown): FxVersion[] {
  let rawList: unknown;
  if (Array.isArray(payload)) {
    rawList = payload;
  } else if (isRecord(payload)) {
    rawList = payload.items ?? payload.versions ?? payload.data;
  }
  if (!Array.isArray(rawList)) {
    throw new ApiError('汇率版本响应格式无效：应为版本数组或包含 items 数组的对象。');
  }
  return rawList.map((item) => {
    if (!isRecord(item)) {
      throw new ApiError('汇率版本响应格式无效：列表元素应为对象。');
    }
    return {
      id: toScalarString(item.id) ?? '',
      rate: toScalarString(item.rate) ?? '',
      effectiveFrom: toScalarString(item.effectiveFrom) ?? '',
      source: toScalarString(item.source) ?? '',
      createdBy: toScalarString(item.createdBy) ?? '',
      reason: toScalarString(item.reason) ?? '',
    };
  });
}

export function fxVersionsUrl(siteId: string): string {
  return `/v1/sites/${encodeURIComponent(siteId)}/fx-versions`;
}

export async function listFxVersions(siteId: string): Promise<FxVersion[]> {
  const response = await fetch(fxVersionsUrl(siteId), {
    method: 'GET',
    headers: { Accept: 'application/json' },
  });
  const payload = await readJsonSafely(response);
  if (!response.ok) {
    throw new ApiError(extractErrorMessage(payload, response.status));
  }
  return parseFxVersions(payload);
}
