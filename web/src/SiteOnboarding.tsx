import { useRef, useState } from 'react';
import type { ChangeEvent, FormEvent } from 'react';
import {
  createSite,
  fxVersionsUrl,
  listFxVersions,
  type CreatedSite,
  type FxVersion,
} from './api';
import {
  buildCreateSiteRequest,
  DEFAULT_FX_RATE,
  PLATFORM_NEW_API,
  PLATFORM_SUB2API,
  validateForm,
  type PlatformType,
  type SiteFormErrors,
  type SiteFormValues,
} from './siteForm';

const INITIAL_VALUES: SiteFormValues = {
  name: '',
  baseUrl: '',
  platformType: PLATFORM_NEW_API,
  fxRate: DEFAULT_FX_RATE,
};

type TextField = 'name' | 'baseUrl' | 'fxRate';

function errorMessage(error: unknown, fallback: string): string {
  return error instanceof Error && error.message.trim() !== '' ? error.message : fallback;
}

export default function SiteOnboarding() {
  const [values, setValues] = useState<SiteFormValues>(INITIAL_VALUES);
  const [errors, setErrors] = useState<SiteFormErrors>({});
  const [submitError, setSubmitError] = useState<string | null>(null);
  const [submitting, setSubmitting] = useState(false);

  const [created, setCreated] = useState<CreatedSite | null>(null);
  const [versions, setVersions] = useState<FxVersion[] | null>(null);
  const [versionsLoading, setVersionsLoading] = useState(false);
  const [versionsError, setVersionsError] = useState<string | null>(null);
  const versionsRequest = useRef(0);

  function clearFieldError(field: keyof SiteFormValues) {
    setErrors((previous) => {
      if (previous[field] === undefined) return previous;
      const next = { ...previous };
      delete next[field];
      return next;
    });
    setSubmitError(null);
  }

  function handleTextChange(field: TextField, value: string) {
    setValues((previous) => ({ ...previous, [field]: value }));
    clearFieldError(field);
  }

  function handlePlatformChange(event: ChangeEvent<HTMLSelectElement>) {
    const platformType = event.target.value as PlatformType;
    setValues((previous) => ({ ...previous, platformType }));
    clearFieldError('platformType');
  }

  async function loadVersions(siteId: string) {
    const requestId = versionsRequest.current + 1;
    versionsRequest.current = requestId;
    setVersionsLoading(true);
    setVersionsError(null);
    try {
      const list = await listFxVersions(siteId);
      if (versionsRequest.current === requestId) {
        setVersions(list);
      }
    } catch (error) {
      if (versionsRequest.current === requestId) {
        setVersions(null);
        setVersionsError(errorMessage(error, '加载汇率版本失败，请稍后重试。'));
      }
    } finally {
      if (versionsRequest.current === requestId) {
        setVersionsLoading(false);
      }
    }
  }

  async function handleSubmit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (submitting) return;

    const fieldErrors = validateForm(values);
    setErrors(fieldErrors);
    if (Object.keys(fieldErrors).length > 0) {
      return;
    }

    setSubmitError(null);
    setSubmitting(true);
    // 新一轮提交开始：丢弃尚未返回的旧汇率版本请求。
    versionsRequest.current += 1;
    setVersionsLoading(false);
    setCreated(null);
    setVersions(null);
    setVersionsError(null);

    try {
      const site = await createSite(buildCreateSiteRequest(values));
      setCreated(site);
      void loadVersions(site.siteId);
    } catch (error) {
      setSubmitError(errorMessage(error, '提交失败，请稍后重试。'));
    } finally {
      setSubmitting(false);
    }
  }

  function handleReloadVersions() {
    if (created) {
      void loadVersions(created.siteId);
    }
  }

  const nameDescribedBy = errors.name ? 'site-name-error' : undefined;
  const baseUrlDescribedBy = errors.baseUrl ? 'base-url-hint base-url-error' : 'base-url-hint';
  const platformDescribedBy = errors.platformType
    ? 'platform-type-hint platform-type-error'
    : 'platform-type-hint';
  const fxRateDescribedBy = errors.fxRate ? 'fx-rate-hint fx-rate-error' : 'fx-rate-hint';

  return (
    <div className="stack">
      <section className="card" aria-labelledby="onboarding-heading">
        <h2 id="onboarding-heading">新建站点</h2>
        <form className="form" onSubmit={handleSubmit} noValidate aria-label="站点接入表单">
          <div className="field">
            <label htmlFor="site-name">站点名称</label>
            <input
              id="site-name"
              name="name"
              type="text"
              autoComplete="off"
              placeholder="例如：主站 New API"
              value={values.name}
              onChange={(event) => handleTextChange('name', event.target.value)}
              aria-invalid={errors.name ? true : undefined}
              aria-describedby={nameDescribedBy}
            />
            {errors.name && (
              <p className="field-error" id="site-name-error" role="alert">
                {errors.name}
              </p>
            )}
          </div>

          <div className="field">
            <label htmlFor="base-url">服务地址</label>
            <input
              id="base-url"
              name="baseUrl"
              type="url"
              autoComplete="off"
              placeholder="https://newapi.example.com"
              value={values.baseUrl}
              onChange={(event) => handleTextChange('baseUrl', event.target.value)}
              aria-invalid={errors.baseUrl ? true : undefined}
              aria-describedby={baseUrlDescribedBy}
            />
            <p className="hint" id="base-url-hint">
              上游站点的根地址，需以 http:// 或 https:// 开头。
            </p>
            {errors.baseUrl && (
              <p className="field-error" id="base-url-error" role="alert">
                {errors.baseUrl}
              </p>
            )}
          </div>

          <div className="field">
            <label htmlFor="platform-type">平台</label>
            <select
              id="platform-type"
              name="platformType"
              value={values.platformType}
              onChange={handlePlatformChange}
              aria-invalid={errors.platformType ? true : undefined}
              aria-describedby={platformDescribedBy}
            >
              <option value={PLATFORM_NEW_API}>New API</option>
              <option value={PLATFORM_SUB2API} disabled>
                Sub2API（后续支持）
              </option>
            </select>
            <p className="hint" id="platform-type-hint">
              首期仅支持 New API；Sub2API 后续支持，当前不可选择。
            </p>
            {errors.platformType && (
              <p className="field-error" id="platform-type-error" role="alert">
                {errors.platformType}
              </p>
            )}
          </div>

          <div className="field">
            <label htmlFor="fx-rate">站点汇率（1 USD 兑 CNY）</label>
            <input
              id="fx-rate"
              name="fxRate"
              type="text"
              inputMode="decimal"
              autoComplete="off"
              value={values.fxRate}
              onChange={(event) => handleTextChange('fxRate', event.target.value)}
              aria-invalid={errors.fxRate ? true : undefined}
              aria-describedby={fxRateDescribedBy}
            />
            <p className="hint" id="fx-rate-hint">
              默认 7（1 USD = 7 CNY），可修改为其他大于 0 的十进制数，例如 7.2；
              以十进制字符串保存为站点首个汇率版本。
            </p>
            {errors.fxRate && (
              <p className="field-error" id="fx-rate-error" role="alert">
                {errors.fxRate}
              </p>
            )}
          </div>

          {submitError && (
            <p className="form-error" role="alert">
              {submitError}
            </p>
          )}

          <div className="actions">
            <button type="submit" className="primary" disabled={submitting}>
              {submitting ? '提交中…' : '创建站点'}
            </button>
          </div>
        </form>
      </section>

      {created && (
        <section className="card result" aria-labelledby="result-heading">
          <h2 id="result-heading">站点已创建</h2>
          <dl className="result-grid">
            <div>
              <dt>站点 ID</dt>
              <dd data-testid="site-id">{created.siteId}</dd>
            </div>
            <div>
              <dt>汇率版本 ID</dt>
              <dd data-testid="fx-version-id">{created.fxVersionId}</dd>
            </div>
            <div>
              <dt>汇率（1 USD 兑 CNY）</dt>
              <dd data-testid="created-fx-rate">{created.fxRate}</dd>
            </div>
          </dl>

          <div className="versions-header">
            <h3>站点汇率版本</h3>
            <button
              type="button"
              className="secondary"
              onClick={handleReloadVersions}
              disabled={versionsLoading || submitting}
            >
              {versionsLoading ? '加载中…' : '刷新汇率版本'}
            </button>
          </div>

          {versionsLoading && (
            <p role="status" className="hint">
              正在加载汇率版本…
            </p>
          )}
          {versionsError && (
            <p className="form-error" role="alert">
              加载汇率版本失败：{versionsError}
            </p>
          )}
          {!versionsLoading && versions && versions.length === 0 && (
            <p className="hint">暂无汇率版本记录。</p>
          )}
          {versions && versions.length > 0 && (
            <div className="table-wrap">
              <table>
                <caption>汇率版本列表</caption>
                <thead>
                  <tr>
                    <th scope="col">版本 ID</th>
                    <th scope="col">汇率</th>
                    <th scope="col">生效时间</th>
                    <th scope="col">来源</th>
                    <th scope="col">操作者</th>
                    <th scope="col">原因</th>
                  </tr>
                </thead>
                <tbody>
                  {versions.map((version, index) => (
                    <tr key={`${version.id}-${index}`}>
                      <td>{version.id || '—'}</td>
                      <td>{version.rate || '—'}</td>
                      <td>{version.effectiveFrom || '—'}</td>
                      <td>{version.source || '—'}</td>
                      <td>{version.createdBy || '—'}</td>
                      <td>{version.reason || '—'}</td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          )}
          <p className="hint endpoint" data-testid="fx-versions-endpoint">
            汇率版本接口：GET {fxVersionsUrl(created.siteId)}
          </p>
        </section>
      )}
    </div>
  );
}
