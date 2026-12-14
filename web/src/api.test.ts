import { describe, expect, it } from 'vitest';
import { ApiError, extractErrorMessage, fxVersionsUrl, parseCreatedSite, parseFxVersions } from './api';

describe('parseCreatedSite', () => {
  it('解析完整响应', () => {
    expect(parseCreatedSite({ siteId: 's-1', fxVersionId: 'fx-1', fxRate: '7' })).toEqual({
      siteId: 's-1',
      fxVersionId: 'fx-1',
      fxRate: '7',
    });
  });

  it('数值型 fxRate 转为字符串', () => {
    expect(parseCreatedSite({ siteId: 's-1', fxVersionId: 'fx-1', fxRate: 7.2 })).toEqual({
      siteId: 's-1',
      fxVersionId: 'fx-1',
      fxRate: '7.2',
    });
  });

  it('缺失字段时列出缺少的字段', () => {
    expect(() => parseCreatedSite({ siteId: 's-1', fxRate: '7' })).toThrow(/fxVersionId/);
    expect(() => parseCreatedSite({})).toThrow(/siteId、fxVersionId、fxRate/);
    expect(() => parseCreatedSite(null)).toThrow(ApiError);
  });
});

describe('parseFxVersions', () => {
  const item = {
    id: 'fx-1',
    rate: '7',
    effectiveFrom: '2026-12-14T00:00:00Z',
    source: 'onboarding_default',
    createdBy: 'system',
    reason: '默认汇率',
  };

  it('接受裸数组与 items/versions/data 包裹', () => {
    expect(parseFxVersions([item])).toEqual([item]);
    expect(parseFxVersions({ items: [item] })).toEqual([item]);
    expect(parseFxVersions({ versions: [item] })).toEqual([item]);
    expect(parseFxVersions({ data: [item] })).toEqual([item]);
  });

  it('缺失的可选展示字段转为空字符串', () => {
    expect(parseFxVersions([{ id: 'fx-1', rate: 7 }])).toEqual([
      { id: 'fx-1', rate: '7', effectiveFrom: '', source: '', createdBy: '', reason: '' },
    ]);
  });

  it('无法识别的响应报可理解的错误', () => {
    expect(() => parseFxVersions({ foo: 'bar' })).toThrow(/汇率版本响应格式无效/);
    expect(() => parseFxVersions([1])).toThrow(/汇率版本响应格式无效/);
  });
});

describe('fxVersionsUrl', () => {
  it('对站点 ID 做 URL 编码', () => {
    expect(fxVersionsUrl('site/1')).toBe('/v1/sites/site%2F1/fx-versions');
  });
});

describe('extractErrorMessage（错误信封解析）', () => {
  it('解析后端真实错误信封：嵌套 message + code + details', () => {
    expect(
      extractErrorMessage(
        {
          error: {
            code: 'validation_error',
            message: 'fxRate must be a decimal greater than 0.',
            details: { field: 'fxRate' },
          },
        },
        400,
      ),
    ).toBe('fxRate must be a decimal greater than 0.（错误码：validation_error；详情：field=fxRate）');
  });

  it('422 信封展示嵌套 message 并附上 code 与全部 details 字段', () => {
    const text = extractErrorMessage(
      {
        error: {
          code: 'platform_not_available',
          message: 'Platform sub2api is not available.',
          details: {
            platformType: 'sub2api',
            status: 'Disabled',
            reason: 'planned for a later phase',
          },
        },
      },
      422,
    );
    expect(text).toBe(
      'Platform sub2api is not available.（错误码：platform_not_available；详情：platformType=sub2api; status=Disabled; reason=planned for a later phase）',
    );
    expect(text).not.toContain('请求失败（HTTP');
  });

  it('嵌套 error 只有 message 时直接展示 message', () => {
    expect(extractErrorMessage({ error: { message: '站点不存在' } }, 404)).toBe('站点不存在');
    expect(extractErrorMessage({ error: { message: '  站点不存在  ' } }, 404)).toBe('站点不存在');
  });

  it('嵌套 error 缺 message 时以 HTTP 状态 + code/details 降级', () => {
    expect(extractErrorMessage({ error: { code: 'platform_not_available' } }, 422)).toBe(
      '请求失败（HTTP 422，错误码：platform_not_available）。',
    );
    expect(
      extractErrorMessage({ error: { code: 'validation_error', details: { field: 'fxRate' } } }, 400),
    ).toBe('请求失败（HTTP 400，错误码：validation_error；详情：field=fxRate）。');
    expect(extractErrorMessage({ error: { details: { field: 'fxRate' } } }, 400)).toBe(
      '请求失败（HTTP 400，详情：field=fxRate）。',
    );
  });

  it('details 支持标量、数组、嵌套值，忽略空值并做长度截断', () => {
    expect(extractErrorMessage({ error: { message: 'x', details: '额外说明' } }, 400)).toBe(
      'x（详情：额外说明）',
    );
    expect(extractErrorMessage({ error: { message: 'x', details: ['a', 1, true] } }, 400)).toBe(
      'x（详情：a, 1, true）',
    );
    expect(
      extractErrorMessage({ error: { message: 'x', details: { blockers: ['a', 'b'] } } }, 409),
    ).toBe('x（详情：blockers=["a","b"]）');
    expect(extractErrorMessage({ error: { message: 'x', details: null } }, 400)).toBe('x');
    expect(extractErrorMessage({ error: { message: 'x', details: {} } }, 400)).toBe('x');

    const long = 'a'.repeat(500);
    const text = extractErrorMessage({ error: { message: 'x', details: { raw: long } } }, 400);
    expect(text).toContain('详情：raw=aaa');
    expect(text.endsWith('…）')).toBe(true);
    expect(text.length).toBeLessThan(260);
  });

  it('兼容嵌套 error 为字符串', () => {
    expect(extractErrorMessage({ error: '服务暂时不可用' }, 503)).toBe('服务暂时不可用');
  });

  it('兼容顶层 message / error / detail / title 字符串', () => {
    expect(extractErrorMessage({ message: '顶层消息' }, 400)).toBe('顶层消息');
    expect(extractErrorMessage({ error: '顶层错误字符串' }, 400)).toBe('顶层错误字符串');
    expect(extractErrorMessage({ detail: '顶层 detail' }, 400)).toBe('顶层 detail');
    expect(extractErrorMessage({ title: '顶层 title' }, 400)).toBe('顶层 title');
  });

  it('顶层 message 优先于嵌套 error；空顶层字段回退到嵌套 error', () => {
    expect(extractErrorMessage({ message: '顶层消息', error: { message: '嵌套消息' } }, 400)).toBe(
      '顶层消息',
    );
    expect(extractErrorMessage({ message: '   ', error: { message: '嵌套消息' } }, 400)).toBe(
      '嵌套消息',
    );
  });

  it('嵌套 error 无可提取信息时继续回退到顶层 detail/title', () => {
    expect(extractErrorMessage({ error: {}, title: '顶层 title' }, 400)).toBe('顶层 title');
    expect(extractErrorMessage({ error: { message: '   ', code: '' }, detail: '顶层 detail' }, 400)).toBe(
      '顶层 detail',
    );
  });

  it('字符串响应体直接展示', () => {
    expect(extractErrorMessage('纯文本错误', 500)).toBe('纯文本错误');
  });

  it('无法识别或为空的响应体回退到通用 HTTP 错误', () => {
    expect(extractErrorMessage({ foo: 'bar' }, 500)).toBe('请求失败（HTTP 500）。');
    expect(extractErrorMessage({ error: { message: '   ', code: '', details: null } }, 400)).toBe(
      '请求失败（HTTP 400）。',
    );
    expect(extractErrorMessage(null, 502)).toBe('请求失败（HTTP 502）。');
    expect(extractErrorMessage('', 400)).toBe('请求失败（HTTP 400）。');
    expect(extractErrorMessage(42, 400)).toBe('请求失败（HTTP 400）。');
  });
});

