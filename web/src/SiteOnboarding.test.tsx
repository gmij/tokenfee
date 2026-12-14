import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, describe, expect, it, vi } from 'vitest';
import App from './App';

const CREATED = { siteId: 'site-001', fxVersionId: 'fx-001', fxRate: '7.2' };

const VERSIONS = [
  {
    id: 'fx-001',
    rate: '7.2',
    effectiveFrom: '2026-12-14T00:00:00Z',
    source: 'configured',
    createdBy: 'operator-1',
    reason: '接入配置',
  },
  {
    id: 'fx-000',
    rate: '7',
    effectiveFrom: '2026-12-13T00:00:00Z',
    source: 'onboarding_default',
    createdBy: 'system',
    reason: '默认汇率',
  },
];

/** 轻量 Response 替身：组件只读取 ok/status/json。 */
function jsonResponse(body: unknown, status = 200): Response {
  return {
    ok: status >= 200 && status < 300,
    status,
    json: async () => body,
  } as unknown as Response;
}

interface FetchHandlers {
  postResponse?: () => Promise<Response>;
  versionsResponse?: () => Promise<Response>;
}

function installFetch(handlers: FetchHandlers = {}) {
  const fetchMock = vi.fn(async (input: RequestInfo | URL, init?: RequestInit): Promise<Response> => {
    const url = String(input);
    const method = (init?.method ?? 'GET').toUpperCase();
    if (url === '/v1/sites' && method === 'POST') {
      return handlers.postResponse ? handlers.postResponse() : jsonResponse(CREATED);
    }
    if (url === `/v1/sites/${CREATED.siteId}/fx-versions` && method === 'GET') {
      return handlers.versionsResponse
        ? handlers.versionsResponse()
        : jsonResponse({ items: VERSIONS });
    }
    throw new Error(`测试未预期的请求：${method} ${url}`);
  });
  vi.stubGlobal('fetch', fetchMock);
  return fetchMock;
}

function callAt(fetchMock: ReturnType<typeof vi.fn>, index: number) {
  const [input, init] = fetchMock.mock.calls[index] as [RequestInfo | URL, RequestInit | undefined];
  return { url: String(input), init };
}

function fxRateInput(): HTMLInputElement {
  return screen.getByLabelText('站点汇率（1 USD 兑 CNY）') as HTMLInputElement;
}

async function fillRequiredFields(user: ReturnType<typeof userEvent.setup>) {
  await user.type(screen.getByLabelText('站点名称'), '主站');
  await user.type(screen.getByLabelText('服务地址'), 'https://newapi.example.com');
}

async function setFxRate(user: ReturnType<typeof userEvent.setup>, value: string) {
  const input = fxRateInput();
  await user.clear(input);
  if (value !== '') {
    await user.type(input, value);
  }
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('站点接入表单', () => {
  it('汇率默认预填 7，平台默认 New API', () => {
    installFetch();
    render(<App />);
    expect(fxRateInput()).toHaveValue('7');
    expect(screen.getByLabelText('平台')).toHaveValue('newapi');
  });

  it('不修改汇率时以 fxRate="7" 提交', async () => {
    const user = userEvent.setup();
    const fetchMock = installFetch();
    render(<App />);
    await fillRequiredFields(user);
    await user.click(screen.getByRole('button', { name: '创建站点' }));

    await waitFor(() => expect(fetchMock).toHaveBeenCalledTimes(2));
    const post = callAt(fetchMock, 0);
    expect(post.url).toBe('/v1/sites');
    expect(post.init?.method).toBe('POST');
    expect(JSON.parse(String(post.init?.body))).toEqual({
      name: '主站',
      platformType: 'newapi',
      baseUrl: 'https://newapi.example.com',
      fxRate: '7',
    });
    await screen.findByRole('table', { name: '汇率版本列表' });
  });

  it('修改汇率为 7.2 后提交正确请求体并展示创建结果', async () => {
    const user = userEvent.setup();
    const fetchMock = installFetch();
    render(<App />);
    await fillRequiredFields(user);
    await setFxRate(user, '7.2');
    expect(fxRateInput()).toHaveValue('7.2');
    await user.click(screen.getByRole('button', { name: '创建站点' }));

    await waitFor(() => expect(fetchMock).toHaveBeenCalledTimes(2));
    const post = callAt(fetchMock, 0);
    expect(post.url).toBe('/v1/sites');
    expect(post.init?.method).toBe('POST');
    expect(post.init?.headers).toMatchObject({ 'Content-Type': 'application/json' });
    expect(JSON.parse(String(post.init?.body))).toEqual({
      name: '主站',
      platformType: 'newapi',
      baseUrl: 'https://newapi.example.com',
      fxRate: '7.2',
    });

    expect(await screen.findByRole('heading', { name: '站点已创建' })).toBeInTheDocument();
    expect(screen.getByTestId('site-id')).toHaveTextContent('site-001');
    expect(screen.getByTestId('fx-version-id')).toHaveTextContent('fx-001');
    expect(screen.getByTestId('created-fx-rate')).toHaveTextContent('7.2');

    const versionsCall = callAt(fetchMock, 1);
    expect(versionsCall.url).toBe('/v1/sites/site-001/fx-versions');
    expect(versionsCall.init?.method).toBe('GET');

    const table = await screen.findByRole('table', { name: '汇率版本列表' });
    const rows = within(table).getAllByRole('row');
    expect(rows).toHaveLength(3);
    expect(within(rows[0]).getAllByRole('columnheader').map((c) => c.textContent)).toEqual([
      '版本 ID',
      '汇率',
      '生效时间',
      '来源',
      '操作者',
      '原因',
    ]);
    expect(within(rows[1]).getAllByRole('cell').map((c) => c.textContent)).toEqual([
      'fx-001',
      '7.2',
      '2026-12-14T00:00:00Z',
      'configured',
      'operator-1',
      '接入配置',
    ]);
    expect(within(rows[2]).getAllByRole('cell').map((c) => c.textContent)).toEqual([
      'fx-000',
      '7',
      '2026-12-13T00:00:00Z',
      'onboarding_default',
      'system',
      '默认汇率',
    ]);
  });

  it.each([
    ['空值', ''],
    ['0', '0'],
    ['0.0', '0.0'],
    ['负数', '-1'],
    ['负小数', '-7.2'],
    ['非数值', 'abc'],
    ['多小数点', '7.2.1'],
    ['科学计数法', '1e3'],
  ])('汇率%s时拒绝提交、提示错误且不发请求', async (_label, rate) => {
    const user = userEvent.setup();
    const fetchMock = installFetch();
    render(<App />);
    await fillRequiredFields(user);
    await setFxRate(user, rate);
    await user.click(screen.getByRole('button', { name: '创建站点' }));

    const alert = await screen.findByRole('alert');
    expect(alert).toHaveTextContent(/汇率/);
    expect(fxRateInput()).toHaveAttribute('aria-invalid', 'true');
    expect(fetchMock).not.toHaveBeenCalled();
    expect(screen.queryByRole('heading', { name: '站点已创建' })).not.toBeInTheDocument();
  });

  it('仅空白字符的汇率同样被拒', async () => {
    const user = userEvent.setup();
    const fetchMock = installFetch();
    render(<App />);
    await fillRequiredFields(user);
    await setFxRate(user, '   ');
    await user.click(screen.getByRole('button', { name: '创建站点' }));

    expect(await screen.findByRole('alert')).toHaveTextContent(/汇率/);
    expect(fetchMock).not.toHaveBeenCalled();
  });

  it('Sub2API 选项禁用并有“后续支持”提示，默认不可选中', () => {
    installFetch();
    render(<App />);
    const select = screen.getByLabelText('平台');
    const sub2api = within(select).getByRole('option', { name: /Sub2API/ });
    expect(sub2api).toBeDisabled();
    expect(within(select).getByRole('option', { name: 'New API' })).toBeEnabled();
    expect(select).toHaveValue('newapi');
    expect(
      screen.getByText('首期仅支持 New API；Sub2API 后续支持，当前不可选择。'),
    ).toBeInTheDocument();
  });

  it('即使绕过界面提交 Sub2API 也被拒绝且不发请求', async () => {
    const user = userEvent.setup();
    const fetchMock = installFetch();
    render(<App />);
    await fillRequiredFields(user);
    const select = screen.getByLabelText('平台');
    fireEvent.change(select, { target: { value: 'sub2api' } });
    await user.click(screen.getByRole('button', { name: '创建站点' }));

    const alert = await screen.findByRole('alert');
    expect(alert).toHaveTextContent(/后续支持/);
    expect(fetchMock).not.toHaveBeenCalled();
    expect(screen.queryByRole('heading', { name: '站点已创建' })).not.toBeInTheDocument();
  });

  it('提交中禁用按钮，完成后恢复', async () => {
    const user = userEvent.setup();
    let resolvePost: (response: Response) => void = () => {};
    const pending = new Promise<Response>((resolve) => {
      resolvePost = resolve;
    });
    installFetch({ postResponse: () => pending });
    render(<App />);
    await fillRequiredFields(user);
    await user.click(screen.getByRole('button', { name: '创建站点' }));

    const pendingButton = await screen.findByRole('button', { name: '提交中…' });
    expect(pendingButton).toBeDisabled();

    await act(async () => {
      resolvePost(jsonResponse(CREATED));
    });
    await screen.findByRole('heading', { name: '站点已创建' });
    await waitFor(() =>
      expect(screen.getByRole('button', { name: '创建站点' })).toBeEnabled(),
    );
    await screen.findByRole('table', { name: '汇率版本列表' });
  });

  it('创建响应缺少字段时显示可理解的错误，不展示成功结果', async () => {
    const user = userEvent.setup();
    installFetch({
      postResponse: async () => jsonResponse({ siteId: 'site-001', fxRate: '7' }),
    });
    render(<App />);
    await fillRequiredFields(user);
    await user.click(screen.getByRole('button', { name: '创建站点' }));

    const alert = await screen.findByRole('alert');
    expect(alert).toHaveTextContent(/缺少必要字段/);
    expect(alert).toHaveTextContent(/fxVersionId/);
    expect(screen.queryByRole('heading', { name: '站点已创建' })).not.toBeInTheDocument();
    expect(screen.getByRole('button', { name: '创建站点' })).toBeEnabled();
  });

  it('创建接口 400 错误信封（嵌套 message/code/details）时展示后端消息与详情并允许重试', async () => {
    const user = userEvent.setup();
    const fetchMock = installFetch({
      postResponse: async () =>
        jsonResponse(
          {
            error: {
              code: 'validation_error',
              message: 'baseUrl must be an absolute http or https URL.',
              details: { field: 'baseUrl' },
            },
          },
          400,
        ),
    });
    render(<App />);
    await fillRequiredFields(user);
    await user.click(screen.getByRole('button', { name: '创建站点' }));

    const alert = await screen.findByRole('alert');
    expect(alert).toHaveTextContent('baseUrl must be an absolute http or https URL.');
    expect(alert).toHaveTextContent('错误码：validation_error');
    expect(alert).toHaveTextContent('详情：field=baseUrl');
    expect(alert).not.toHaveTextContent('请求失败（HTTP 400');
    expect(fetchMock).toHaveBeenCalledTimes(1);
    expect(screen.queryByRole('heading', { name: '站点已创建' })).not.toBeInTheDocument();
    expect(screen.getByRole('button', { name: '创建站点' })).toBeEnabled();
  });

  it('创建接口 422 错误信封（含多个 details 字段）时展示 message、code 与 details', async () => {
    const user = userEvent.setup();
    installFetch({
      postResponse: async () =>
        jsonResponse(
          {
            error: {
              code: 'platform_not_available',
              message: 'Platform sub2api is not available: planned for a later phase.',
              details: { platformType: 'sub2api', status: 'Disabled', reason: 'planned for a later phase' },
            },
          },
          422,
        ),
    });
    render(<App />);
    await fillRequiredFields(user);
    await user.click(screen.getByRole('button', { name: '创建站点' }));

    const alert = await screen.findByRole('alert');
    expect(alert).toHaveTextContent('Platform sub2api is not available: planned for a later phase.');
    expect(alert).toHaveTextContent('错误码：platform_not_available');
    expect(alert).toHaveTextContent('platformType=sub2api');
    expect(alert).toHaveTextContent('status=Disabled');
    expect(alert).toHaveTextContent('reason=planned for a later phase');
    expect(alert).not.toHaveTextContent('请求失败（HTTP 422');
    expect(screen.queryByRole('heading', { name: '站点已创建' })).not.toBeInTheDocument();
    expect(screen.getByRole('button', { name: '创建站点' })).toBeEnabled();
  });

  it('兼容顶层 message 错误响应', async () => {
    const user = userEvent.setup();
    installFetch({
      postResponse: async () => jsonResponse({ message: '服务地址无效' }, 400),
    });
    render(<App />);
    await fillRequiredFields(user);
    await user.click(screen.getByRole('button', { name: '创建站点' }));

    const alert = await screen.findByRole('alert');
    expect(alert).toHaveTextContent('服务地址无效');
    expect(screen.queryByRole('heading', { name: '站点已创建' })).not.toBeInTheDocument();
  });

  it('兼容顶层 error 字符串错误响应', async () => {
    const user = userEvent.setup();
    installFetch({
      postResponse: async () => jsonResponse({ error: '站点名称已存在' }, 409),
    });
    render(<App />);
    await fillRequiredFields(user);
    await user.click(screen.getByRole('button', { name: '创建站点' }));

    const alert = await screen.findByRole('alert');
    expect(alert).toHaveTextContent('站点名称已存在');
    expect(alert).not.toHaveTextContent('请求失败（HTTP 409');
  });

  it('汇率版本加载失败时保留创建结果并提示错误', async () => {
    const user = userEvent.setup();
    installFetch({
      versionsResponse: async () =>
        jsonResponse(
          { error: { code: 'internal_error', message: '汇率服务不可用', details: null } },
          500,
        ),
    });
    render(<App />);
    await fillRequiredFields(user);
    await user.click(screen.getByRole('button', { name: '创建站点' }));

    expect(await screen.findByRole('heading', { name: '站点已创建' })).toBeInTheDocument();
    const alert = await screen.findByRole('alert');
    expect(alert).toHaveTextContent(/加载汇率版本失败/);
    expect(alert).toHaveTextContent('汇率服务不可用');
    expect(alert).toHaveTextContent('错误码：internal_error');
    expect(alert).not.toHaveTextContent('请求失败（HTTP 500');
    expect(screen.getByTestId('site-id')).toHaveTextContent('site-001');
  });

  it('可点击“刷新汇率版本”重新请求并展示最新列表', async () => {
    const user = userEvent.setup();
    let versionLoads = 0;
    const fetchMock = installFetch({
      versionsResponse: async () => {
        versionLoads += 1;
        if (versionLoads === 1) {
          return jsonResponse({ items: [VERSIONS[1]] });
        }
        return jsonResponse(VERSIONS);
      },
    });
    render(<App />);
    await fillRequiredFields(user);
    await user.click(screen.getByRole('button', { name: '创建站点' }));

    const table = await screen.findByRole('table', { name: '汇率版本列表' });
    expect(within(table).getAllByRole('row')).toHaveLength(2);

    await user.click(screen.getByRole('button', { name: '刷新汇率版本' }));
    await waitFor(() =>
      expect(within(screen.getByRole('table', { name: '汇率版本列表' })).getAllByRole('row')).toHaveLength(3),
    );
    expect(fetchMock).toHaveBeenCalledTimes(3);
    expect(callAt(fetchMock, 2).url).toBe('/v1/sites/site-001/fx-versions');
  });
});
