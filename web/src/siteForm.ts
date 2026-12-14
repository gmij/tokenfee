/** 站点接入表单的取值、默认值与客户端校验（纯函数，便于单测）。 */

export const PLATFORM_NEW_API = 'newapi' as const;
export const PLATFORM_SUB2API = 'sub2api' as const;
export type PlatformType = typeof PLATFORM_NEW_API | typeof PLATFORM_SUB2API;

/** 站点默认结算汇率：1 USD = 7 CNY。 */
export const DEFAULT_FX_RATE = '7';

export interface SiteFormValues {
  name: string;
  baseUrl: string;
  platformType: PlatformType;
  fxRate: string;
}

export type SiteFormErrors = Partial<Record<keyof SiteFormValues, string>>;

/** 只接受普通十进制写法：7、7.2、0.5、.5（不接受科学计数法、正负号、千分位等）。 */
const DECIMAL_PATTERN = /^(?:\d+(?:\.\d+)?|\.\d+)$/;

/** 返回汇率错误提示；合法时返回 null。合法值以去空白后的十进制字符串提交。 */
export function validateFxRate(raw: string): string | null {
  const value = raw.trim();
  if (value === '') {
    return '请输入汇率（默认 7，1 USD 兑 CNY）。';
  }
  if (!DECIMAL_PATTERN.test(value)) {
    return '汇率必须是有效的十进制数值，例如 7 或 7.2。';
  }
  const rate = Number(value);
  if (!Number.isFinite(rate) || rate <= 0) {
    return '汇率必须大于 0。';
  }
  return null;
}

export function validateBaseUrl(raw: string): string | null {
  const value = raw.trim();
  if (value === '') {
    return '请输入服务地址。';
  }
  try {
    const parsed = new URL(value);
    if (parsed.protocol !== 'http:' && parsed.protocol !== 'https:') {
      return '服务地址需以 http:// 或 https:// 开头。';
    }
    if (parsed.hostname === '') {
      return '服务地址缺少主机名。';
    }
  } catch {
    return '服务地址不是有效的 URL，例如 https://newapi.example.com。';
  }
  return null;
}

export function validateForm(values: SiteFormValues): SiteFormErrors {
  const errors: SiteFormErrors = {};

  if (values.name.trim() === '') {
    errors.name = '请输入站点名称。';
  }

  const baseUrlError = validateBaseUrl(values.baseUrl);
  if (baseUrlError) {
    errors.baseUrl = baseUrlError;
  }

  if (values.platformType === PLATFORM_SUB2API) {
    errors.platformType = 'Sub2API 首期不可用，后续支持；当前仅支持 New API。';
  } else if (values.platformType !== PLATFORM_NEW_API) {
    errors.platformType = '不支持的平台类型，当前仅支持 New API。';
  }

  const fxRateError = validateFxRate(values.fxRate);
  if (fxRateError) {
    errors.fxRate = fxRateError;
  }

  return errors;
}

export interface CreateSiteRequest {
  name: string;
  platformType: PlatformType;
  baseUrl: string;
  fxRate: string;
}

/** 按 POST /v1/sites 约定组装请求体；fxRate 保持十进制字符串。 */
export function buildCreateSiteRequest(values: SiteFormValues): CreateSiteRequest {
  return {
    name: values.name.trim(),
    platformType: values.platformType,
    baseUrl: values.baseUrl.trim(),
    fxRate: values.fxRate.trim(),
  };
}
