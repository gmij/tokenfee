import { describe, expect, it } from 'vitest';
import {
  buildCreateSiteRequest,
  DEFAULT_FX_RATE,
  PLATFORM_NEW_API,
  validateForm,
  validateFxRate,
  type PlatformType,
  type SiteFormValues,
} from './siteForm';

const validValues: SiteFormValues = {
  name: '主站',
  baseUrl: 'https://newapi.example.com',
  platformType: PLATFORM_NEW_API,
  fxRate: '7',
};

describe('validateFxRate', () => {
  it.each(['7', '7.2', '0.5', '.5', '007.20', ' 7.2 '])('接受合法正十进制值 %j', (raw) => {
    expect(validateFxRate(raw)).toBeNull();
  });

  it.each(['', '   ', '0', '0.0', '0.000', '-1', '-7.2', 'abc', '7.2.1', '1e3', '+7', 'NaN', 'Infinity', '7,2'])(
    '拒绝非法汇率 %j',
    (raw) => {
      expect(validateFxRate(raw)).toMatch(/汇率/);
    },
  );
});

describe('validateForm', () => {
  it('合法表单无错误', () => {
    expect(validateForm(validValues)).toEqual({});
  });

  it('空名称与空服务地址被拒', () => {
    const errors = validateForm({ ...validValues, name: '  ', baseUrl: '' });
    expect(errors.name).toMatch(/站点名称/);
    expect(errors.baseUrl).toMatch(/服务地址/);
  });

  it.each(['ftp://newapi.example.com', 'not-a-url'])('非法服务地址 %j 被拒', (baseUrl) => {
    expect(validateForm({ ...validValues, baseUrl }).baseUrl).toMatch(/服务地址/);
  });

  it('Sub2API 被拒并提示后续支持', () => {
    const errors = validateForm({ ...validValues, platformType: 'sub2api' as PlatformType });
    expect(errors.platformType).toMatch(/Sub2API/);
    expect(errors.platformType).toMatch(/后续支持/);
  });

  it('未知平台被拒', () => {
    const errors = validateForm({ ...validValues, platformType: 'other' as PlatformType });
    expect(errors.platformType).toMatch(/不支持的平台/);
  });
});

describe('buildCreateSiteRequest', () => {
  it('默认汇率为 7，字段去首尾空白，汇率保持十进制字符串', () => {
    expect(DEFAULT_FX_RATE).toBe('7');
    expect(
      buildCreateSiteRequest({
        ...validValues,
        name: ' 主站 ',
        baseUrl: ' https://newapi.example.com ',
        fxRate: ' 7.20 ',
      }),
    ).toEqual({
      name: '主站',
      platformType: 'newapi',
      baseUrl: 'https://newapi.example.com',
      fxRate: '7.20',
    });
  });
});
