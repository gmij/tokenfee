# TokenFee Web — 站点接入页

React + TypeScript + Vite 实现的最小“站点接入”页面：填写站点名称、服务地址、平台与站点汇率，提交到后端 `POST /v1/sites`，展示创建结果与站点汇率版本。

## 环境与安装

- Node.js >= 20（本次验证环境：Node v24.22.3、npm 11.16.0）
- 在 `web/` 目录安装依赖：

```powershell
cd web
npm install
```

## 运行命令

```powershell
# 开发服务器（默认 http://localhost:5173），/v1 代理到 http://localhost:5080
npm run dev

# 自动化测试（vitest + React Testing Library，mock fetch，不连接真实后端）
npm test

# 类型检查 + 生产构建，产物在 web/dist/
npm run build

# 本地预览构建产物（同样代理 /v1 到后端）
npm run preview

# 监听模式跑测试（可选）
npm run test:watch
```

### 代理目标覆盖

`vite.config.ts` 中 `server.proxy` 与 `preview.proxy` 都将 `/v1` 代理到 `http://localhost:5080`。可通过环境变量 `VITE_API_PROXY_TARGET` 覆盖（进程环境变量或 `web/.env.local` 均可）：

```powershell
$env:VITE_API_PROXY_TARGET = 'http://localhost:5081'
npm run dev
```

```dotenv
# web/.env.local
VITE_API_PROXY_TARGET=http://localhost:5081
```

## 页面行为

- **站点名称 `name`**：必填。
- **服务地址 `baseUrl`**：必填，需为 `http://` 或 `https://` URL。
- **平台 `platformType`**：`New API` 可选（值 `newapi`）；`Sub2API` 选项禁用并提示“Sub2API 后续支持”，默认选中 New API。若绕过界面提交 `sub2api`，前端校验拒绝且不发请求。
- **汇率 `fxRate`**：默认预填 `7`（1 USD = 7 CNY），可修改；空、仅空白、0、负数、非十进制数值（如 `abc`、`1e3`、`7.2.1`）在前端被拒绝并显示错误，不发起请求；合法正值以十进制字符串提交（去除首尾空白，如 `7.2`）。
- 提交期间按钮禁用并显示“提交中…”。
- 成功后展示站点 ID、汇率版本 ID 与汇率；随后自动 `GET /v1/sites/{siteId}/fx-versions` 展示版本列表（版本 ID、汇率、生效时间、来源、操作者、原因），并提供“刷新汇率版本”按钮重新加载。
- 错误提示使用 `role="alert"`，字段使用语义化 `label`、`aria-invalid` 与 `aria-describedby`；结果区域与版本表格带标题/说明。

## 接口契约（前端约定）

```http
POST /v1/sites
Content-Type: application/json

{
  "name": "主站",
  "platformType": "newapi",
  "baseUrl": "https://newapi.example.com",
  "fxRate": "7.2"
}

200 OK
{ "siteId": "...", "fxVersionId": "...", "fxRate": "7.2" }
```

- 响应缺少 `siteId`、`fxVersionId`、`fxRate` 任一字段时，页面显示“站点创建响应缺少必要字段：…”并列出缺失字段，不展示成功结果。

### 错误响应解析

后端真实错误信封（`application/json`，camelCase 字段）示例：

```json
{
  "error": {
    "code": "validation_error",
    "message": "fxRate must be a decimal greater than 0.",
    "details": { "field": "fxRate" }
  }
}
```

非 2xx 响应由 `extractErrorMessage` 按以下顺序解析并展示：

1. 响应体为字符串：直接展示。
2. 顶层 `message` 字符串（兼容旧格式，优先于其他字段）。
3. 顶层 `error` 字符串（兼容旧格式）。
4. 顶层 `error` 对象（后端真实信封）：优先展示 `error.message`；若有 `code` / `details`，追加为 `（错误码：<code>；详情：<details>）`。`details` 渲染为键值摘要（如 `field=fxRate`、`platformType=sub2api; status=Disabled; reason=...`），数组/对象值以紧凑 JSON 展示，整体截断至 200 字符以内。
5. 嵌套 `error` 缺少 `message` 时：以 `请求失败（HTTP 状态码，错误码：…；详情：…）。` 降级展示 `code` / `details`。
6. 顶层 `detail` / `title` 字符串（兼容旧格式）。
7. 以上均无法识别时回退为 `请求失败（HTTP 状态码）。`。

示例展示结果：`fxRate must be a decimal greater than 0.（错误码：validation_error；详情：field=fxRate）`；422 `platform_not_available` 会展示后端 message、错误码及 `platformType`/`status`/`reason` 详情。

```http
GET /v1/sites/{siteId}/fx-versions
```

- 前端兼容以下响应形态：裸数组 `[...]`，或 `{ "items": [...] }` / `{ "versions": [...] }` / `{ "data": [...] }`。
- 列表元素字段：`id`、`rate`、`effectiveFrom`、`source`、`createdBy`、`reason`（缺失的展示字段显示 `—`）。
- 若后端实际字段大小写或包裹结构不同，请同步调整 `src/api.ts` 或后端响应。

## 自动化测试覆盖

测试位于 `src/SiteOnboarding.test.tsx`、`src/siteForm.test.ts`、`src/api.test.ts`，均通过 `vi.stubGlobal('fetch', ...)` 使用内存替身，不连接真实后端。

| 用例 | 覆盖内容 |
| --- | --- |
| TC-09（UI 部分） | 汇率默认显示 `7`；默认提交 `fxRate: "7"`；修改为 `7.2` 后请求体为 `{ name, platformType, baseUrl, fxRate }`；空/空白/0/0.0/负数/非数值/科学计数法被拒且不发请求；成功响应展示站点 ID、汇率版本 ID 与汇率；可加载并刷新汇率版本列表 |
| TC-08（UI 部分） | Sub2API 选项禁用并提示“后续支持”；绕过界面提交 Sub2API 被拒且不发请求 |
| 健壮性 | 提交中禁用按钮；响应缺少字段显示可理解错误；400/422 后端错误信封展示嵌套 `error.message`、`code` 与 `details`；兼容顶层 `message` / `error` 字符串；嵌套 `error` 缺 message 时以 code/details 降级；版本列表加载失败保留创建结果并提示错误 |

## 目录结构

```text
web/
├─ index.html
├─ vite.config.ts        # React 插件、/v1 代理、vitest(jsdom) 配置
├─ tsconfig.json
├─ src/
│  ├─ main.tsx           # 入口
│  ├─ App.tsx            # 页面外壳
│  ├─ SiteOnboarding.tsx # 站点接入表单与结果展示
│  ├─ siteForm.ts        # 默认值、校验、请求体组装（纯函数）
│  ├─ api.ts             # POST /v1/sites 与 GET fx-versions 客户端及响应校验
│  ├─ styles.css
│  └─ ...test.ts(x)      # 自动化测试
└─ README.md
```

## 限制

- 本页仅负责站点接入与汇率版本展示，不包含 PAT/连接配置、同步、计价、账单等其余功能。
- Sub2API 首期不可用，后续支持；本页不发起任何 Sub2API 请求。
- 构建产物与 `node_modules/` 不纳入版本控制（见 `web/.gitignore`）。
