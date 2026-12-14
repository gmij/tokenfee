# Super NewAPI 分销与结算系统 · 总体设计 v1.3

评审稿 · 2026-12-14 · 依据本地 QuantumNous/new-api 子模块 65e80c796（设计依据 8542c9d 为其祖先）和历史 distribution-prototype 参考。本文为设计方案；当前仓库已实现适配器隔离、New API 只读适配器、站点汇率与站点接入页面的开发切片，但尚未连接生产实例、真实 M0 核对未执行，完整系统级功能（生产持久化方案、邮件等）仍待后续。文中数字为验算样例，非真实站点测量。

## 01　先跑通一张账单

平台通过端口-适配器接入源站：首期只实现 New API 只读适配器，先接入 A、B 两台 New API，给分销商甲划定可认领的账号池。Sub2API 首期仅保留禁用占位，未取得源码与实例，不验证、不发起请求、不在界面或接口启用，后续经独立适配器接入。甲新建下游「远山」，从池中选 A 的 42 号和 B 的 42 号，设置两组报价。运营检查当天两边的真实日志和各自余额。月底远山收到一张按实例、账号、分组、模型拆开的对账单，甲看到应付平台的金额和销售毛利。平台可以从每个小计追到源记录和当时的合同。

**首期边界**　New API 继续负责请求转发、实际模型访问和额度扣减。Super NewAPI 负责业务归属、报价、对账、预付流水和结算。只读接入无法在源站封禁模型、创建调用密钥或同步调余额。界面分别显示「合同覆盖」与「源站实际使用」，超范围调用进入待核对，不能静默丢弃或自动放行计费。核心业务与接口只依赖平台无关契约，New API 的 PAT、路径、日志类型码与字段归一化均封装在适配器内。

## 02　部署与数据流

在原 Compose 旁增加 compose.super.yaml，新增 super-newapi 一个服务。建议 ASP.NET Core + 后台任务，React + TypeScript 静态资源随服务发布。复用现有 PostgreSQL 进程时另建 super_billing 库和独立账号，仅授权业务库。无 PostgreSQL 的部署可接外部独立库。源站即使改用 MySQL 或 ClickHouse，接入方式也不变。

业务核心按端口-适配器（Ports & Adapters）组织，只依赖平台无关契约。模块边界：Core（平台无关领域模型、端口、十进制金额与时间窗规则）；Adapters.NewApi（HTTP 客户端、DTO、PAT 认证、字段白名单解析与归一化、错误映射）；Adapters.Sub2Api 仅注册禁用占位；Adapters.Testing 为伪适配器；Api/Worker 为组合根。依赖方向 Adapters → Core；Api/Worker 仅经适配器注册表解析平台，核心不出现按平台名分支的判断逻辑。核心契约不含 New API 专有字段、路径或类型码，原始平台字段只存隔离的证据表。

适配器隔离是首期设计约束，不是后续优化：Core 不引用任何平台适配器，平台差异不得进入核心契约；首期用 Adapters.Testing 与 Sub2API 禁用占位验证该边界，新增平台只增加适配器，不修改核心契约。

~~~mermaid
flowchart TD
  U["平台 / 分销商 / 财务"] --> W["经营后台"]
  W --> S["业务 API 与权限校验"]
  S --> D[("独立业务库")]
  J["同步与结算任务"] --> D
  J --> R["适配器注册表"]
  R --> A["New API A"]
  R --> B["New API B"]
  J --> M["邮件服务"]
~~~

~~~mermaid
flowchart LR
  subgraph ROOT["Api / Worker（组合根）"]
    REG["适配器注册表"]
  end
  REG --> NA["Adapters.NewApi（首期，只读）"]
  REG -.-> S2["Adapters.Sub2Api（禁用占位）"]
  REG --> TST["Adapters.Testing（伪适配器）"]
  subgraph CORE["Core（平台无关）"]
    PORT["适配器端口"]
    DOM["站点 / 授权 / 归属 / 事件 / 计价 / 对账 / 账单 / 资金"]
  end
  NA --> PORT
  TST --> PORT
  S2 -.-> PORT
  PORT --- DOM
  DOM --> DB[("独立业务库")]
  NA --> SRC["New API 源站（管理 PAT / 个人 PAT）"]
~~~

箭头表示依赖与实现方向：Adapters 实现 Core 定义的端口，Core 不引用 Adapters；禁用或移除 New API 适配器后核心仍可运行并提示平台不可用，新增平台无需修改核心契约。

- 内网实例通过受信 Compose 服务地址访问，异地实例用 HTTPS。平台管理员维护地址白名单，禁止跳转和任意代理。服务端按授权连接加载独立凭证，浏览器只能看到尾号、授权能力和最近验证时间。日志、异常、备份中避免明文密钥。平台差异不进入浏览器与核心接口。
- 任务用数据库租约互斥，实例分开限流、重试和记录进度。单实例故障不拖累其他实例。首期无需新增消息队列。独立库定期备份并验证恢复，密钥单独托管。
- 独立登录和角色授权。平台管理员维护实例和分配范围，财务复核、关账、冲销，分销商管理员管理名下下游和销售报价，业务员只看获授权客户。收件人首期无需登录后台。

## 03　从页面到操作

| 页面 | 关键操作 | 约束 |
|---|---|---|
| 经营概览 | 按实例、分销商、下游切换消耗、应收、应付、毛利和待处理数 | 展示数据截至时间，缺数据标部分汇总 |
| 实例中心 | 新增站点接入（name、platformType（首期仅 newapi）、baseUrl、可选 fxRate（默认 "7"））、密钥引用、兼容用户 ID，测试连接（真实主体以 probe 为准），查看版本、权限、计量单位和同步覆盖区间 | 只向平台开放，切换到另一套源数据须新建实例；Sub2API 首期不可选，缺少有效汇率时提示待配置；手填主体与 probe 真实主体冲突时拒绝 |
| 站点汇率 | 查看站点汇率版本（id、rate、baseCurrency、quoteCurrency、effectiveFrom、source、createdBy、createdAt、reason），追加新版本（rate、effectiveFrom、reason） | 只追加不覆盖，生效区间不重叠、生效时间单调；变更不回溯已发布价格版本与已确认/已关账账单 |
| 分销商 | 新增、邀请成员、划账号池、授权分组和模型、设置平台供货价 | 经销商无法枚举全站账号，平台采购成本仅平台可见 |
| 下游档案 | 从授权池选一个或多个账号，维护联系人、分组、模型、折扣、账单订阅 | 整账号或独占 Key 按时段唯一归属，转移保留历史 |
| 用量与日志 | 按来源、下游、日期、分组、模型、令牌名、请求号筛选，查看计费依据与连接/账号覆盖 | 仅真实数据，失败、无记录、未同步分别显示；覆盖按连接/账号范围展示，个人连接仅证明本人账号 |
| 余额与资金 | 按实例列原始额度和折算余额，另列预付、已结、冻结、可用金额 | 源站额度不跨站共用，预付账与源站余额分开 |
| 对账中心 | 自选周期和分组，预览、追溯、导出、确认、冲销 | 部分范围可出对账报告，正式扣款不得重复；站点覆盖非 complete 时以 coverage_* 阻断确认 |
| 订阅与异常 | 日周月发送、失败重试、未映射账号、缺价、迟到退款、断档 | 每项可定位受影响的实例、账期、责任人和处理记录 |

所有列表、详情、总数、导出、缓存和邮件任务都必须在服务端校验分销商范围。以事件发生时有效的绑定决定历史归属，当前操作者还须有对应组织权限。转户后原分销商只能看原时段，不能再看当前余额。分销商日志保留原始时间、模型、分组、令牌别名、输入输出量、原始计量值、状态及请求号，隐藏上游渠道、内部成本、IP、原始错误正文和管理员扩展信息；平台原始字段与类型码只留在适配器证据层。页面与业务 API 只出现平台无关字段，不出现 New API 的日志类型码、路径或专有字段；缺有效站点汇率时显示待配置并阻断相关计价，不按 7 显示结果。

## 04　源站接口契约

首期只实现 New API 只读适配器（管理 PAT 与个人 PAT）。适配器按端口-适配器隔离：Core 只依赖平台无关契约；New API 的认证、路径、日志类型码、字段归一化与错误映射封装在 Adapters.NewApi；Sub2API 仅注册禁用占位，未验证、不发起请求，首期界面与接口不可启用。平台原始字段只进入隔离的证据表，核心契约、业务 API 与页面不出现 New API 专有字段、路径或类型码。

New API 管理模式全站读取使用专用管理员的访问令牌 nap_，通过 Authorization 请求头以 Bearer 方式传入。由管理员在 /security 的访问令牌卡片完成安全验证后生成。模型调用密钥 sk- 不适用，也不作为首期授权方式。按版本兼容 New-Api-User。权限目录受角色影响，以实际探测为准，不能用个人日志冒充全站。

**平台无关适配器契约**

| 端口 / 能力 | 平台无关职责 | 输出与约束 |
|---|---|---|
| `ISourceAdapter.ProbeAsync`（能力探测） | 只读探测版本、计量配置与能力清单 | 返回版本、计量配置快照、能力状态（通过、缺权限、不支持、连接失败等）与统一错误；不产生业务写入 |
| `IAccountReader`（账号与余额） | 读取账号与余额快照 | 不透明源账号引用、账号属性、额度/余额与采集时间、币种/单位；缺值不补零，不输出密钥 |
| `IUsageReader`（分窗明细/导出、统计与 Key 归属线索） | 按 UTC 半开区间 [from, to) 获取明细、导出与统计 | 统一事件、统计结果、完整性、不透明游标、源记录 ID/指纹/重复序号与不透明 Key 引用；导出完整性与重试由适配器处理 |
| `IGroupCatalogReader`（分组字典） | 读取分组与模型分组字典 | 平台无关分组引用与名称；实际计价以事件分组为准 |
| `IPricingReferenceReader`（计价参考） | 读取模型候选与当前参考价 | 仅作参考，不覆盖历史合同 |
| `IChannelMapReader`（可选渠道映射） | 读取平台维护的渠道映射 | 可选能力；不读取密钥明文，不进入核心契约 |
| `IWalletReader`（可选钱包/订阅） | 按能力读取充值、钱包与订阅 | 单独列示，不与余额或用量混加；不支持时声明能力缺失 |

输入输出使用 UTC 半开区间 [from, to)、十进制数或字符串、不透明游标；源站时间单位（含结束秒）、分页与导出格式由适配器内部处理。能力端口按探测结果调用，缺少某项能力不影响其他已授权能力。核心统一事件只保留平台无关字段：event kind（消费/退款/其他）、source account/key ref（不透明字符串）、group、model、event time、charge（计量值或多币种金额，可空）、倍率、计费来源、完整性、源记录 ID/指纹/重复序号及来源连接；原始平台字段仅存隔离的证据表。Adapters.Testing 通过实现同一组端口验证核心不依赖平台。

| 统一错误 | 含义 | 核心处理 |
|---|---|---|
| `AuthExpired` | 认证过期或凭证失效 | 暂停该连接采集，恢复需重新授权；不把失败当作零数据 |
| `PermissionDenied` | 认证有效但缺所需权限 | 对应能力标记缺权限，不进入该能力采集；其他能力可继续 |
| `NotSupported` | 源站或适配器不支持该能力 | 能力标记不支持，不发起该能力请求 |
| `RateLimited` | 源站限流 | 按实例退避重试，不推进窗口进度 |
| `ExportBusy` | 导出任务占用 | 等待或退避重试，保留上一成功版本，不发布半成品 |
| `WindowRejected` | 时间窗被源站拒绝（跨度、参数或权限范围） | 阻断该窗口并记录原因，保留上一成功版本；当前切片不自动切窗，后续按源站最大跨度切窗 |
| `Transient` | 网络、超时或临时服务错误 | 按实例重试；失败保留上一成功版本，不自动记账 |
| `IncompleteExport` | 导出末行成功标记、data.count 或行数不一致、截断 | 不发布，保留上一成功版本并标记受影响区间 |
| `InvalidResponse` | HTTP 状态、业务 success 或响应结构不符合契约 | 不猜测字段、不发布；标记异常与区间待核对 |

适配器只输出统一错误分类和固定的安全说明；源站原始错误正文不进入业务 API、核心字段或证据表，源站 message 仅在适配器内用于错误分类；结构校验与字段校验失败也只用通用描述，不携带平台字段名。

**New API 首期实现（子模块基线 65e80c796）**

开发基线为仓库根目录 new-api 子模块当前提交 65e80c796；设计依据 8542c9d 为其祖先。子模块仅作开发核对与更新入口（更新用 git submodule update --remote，升级前需评审），不修改上游源码、不作为运行依赖。设计依据与当前提交的差异（如个人统计按 user_id 限定）由 M0 对部署版本实测校验。

| 能力 | 权限（按实际角色探测） | 管理 PAT 路径 | 个人 PAT 路径 | 消费方式与限制 |
|---|---|---|---|---|
| 基础信息 | 有效凭证 | /api/status | /api/status | 保存版本、quota_per_unit、显示单位与 R源 的时间快照 |
| 账号与余额 | 管理 user:read；个人 profile:read | /api/user/ 与 /api/user/:id | /api/user/self | 管理连接分页获取 id、名称、group、quota、used_quota、request_count；个人连接只读本人 |
| 全站/本人明细 | 管理 log:read；个人 usage:read | /api/log/ | /api/log/self | 管理为全站逐笔明细，个人仅本人记录；不能用个人日志冒充全站 |
| 统计 | 管理 log:read；个人 usage:read | /api/log/stat | /api/log/self/stat | 与明细交叉核对；65e80c796 个人统计按 user_id 限定，需 M0 核对部署版本 |
| 分窗导出 | 管理 log:read；个人 usage:read | /api/log/export | /api/log/self/export | NDJSON 分窗同步；个人导出先读取导出开关；当前切片不读取源站最大跨度、不自动切窗，超限窗口由源站拒绝（WindowRejected）时阻断；校验末行 success 与 data.count |
| 分组 | group:read（按实际角色探测） | /api/group/ | 无 | 获取分组字典，实际计价看事件分组；缺权限时能力标记缺失 |
| 计价参考 | 按实际可见性 | /api/pricing | 不支持（首期个人 PAT 不调用） | 模型候选和当前参考价，不覆盖历史合同；不可用时不启用 |
| 渠道映射（可选） | channel:read | /api/channel/ | 不支持 | 仅平台维护渠道映射，拒绝读取密钥 |
| 钱包/订阅（可选） | 个人 wallet:read | 不支持 | /api/user/topup/self 与 /api/subscription/self | 充值、订阅单列，不与余额或用量混加；能力缺失不影响其他查询 |
| Key 归属线索 | 随明细权限 | /api/log/ 返回的令牌标识 | /api/log/self 返回的令牌标识 | 适配器内部映射为不透明 key ref；不读取 sk- 或密钥明文 |

接入向导逐项显示通过、缺权限、不支持、连接失败。先查用户和一小段日志，验证返回结构及业务 success，空数据只说明接口可读。缺渠道可继续，缺全站权限时可单独配置个人连接。旧版本缺导出则分页回读并标识校验能力，无法证明覆盖完整时只给预览。

New API 适配器内部同时校验 HTTP 状态、业务 success 与响应结构；导出须核对末行 success 与 data.count，失败保留上一成功版本、不发布；导出关闭时回退分页并标记覆盖不可证明、只给预览。日志 type 2/6 与 other.group_ratio/user_group_ratio 等平台值只在适配器内映射，缺值与 0 分开，未知或冲突进入待核对；类型码、路径与原始字段不进入核心契约。禁止调用写接口、渠道密钥接口或读取 sk-。个人 PAT 只探测本人接口，不尝试全站读取。

当前开发切片的 New API 适配器已实现管理/个人 PAT 只读探测与主读取路径（本地受控夹具验证，未连真实实例）；计价参考、渠道映射、钱包/订阅能力返回 `NotSupported`，独立 Key 列表能力在探针中标记 `not_supported`，表中计价参考、渠道映射、钱包/订阅行保留为后续可选能力设计。Key 归属线索仍从明细的令牌标识映射为不透明 key ref，不单独调用 Key 列表。

**Sub2API 后续参考（未验证，首期禁用）**

Sub2API 首期仅注册禁用占位：未取得本地源码与实例，未验证，不发起任何网络请求，界面与接口不可创建可同步的 Sub2API 站点或连接，直接创建或同步被拒绝并提示后续支持。下表仅为后续接入参考，不构成本期契约、实现或验收依据。

| 参考接入 | 认证与费用（参考） | 可用明细和限制（待实测） |
|---|---|---|
| Sub2API 管理员 | 受限管理密钥用 x-api-key，或管理员 JWT；优先授予受限只读权限 | /api/v1/admin/usage 与 /api/v1/admin/usage/stats，按策略实测 |
| Sub2API 普通用户 | 本人授权的 Bearer JWT，/api/v1/user/profile 读取身份与余额 | /api/v1/usage 与 /api/v1/usage/stats，按 api_key_id 过滤；认证过期暂停，正式续期机制未验证 |
| Sub2API 调用 Key | /v1/usage 返回该 Key 可见的额度或套餐信息、按日和模型汇总等 | 汇总可能不齐，限监控与核对，不伪造逐笔明细，不自动出具逐笔账单 |

### 04.1　站点、授权连接和业务归属

站点记录 platformType（首期仅 newapi）、baseUrl、版本、计量配置和站点默认结算汇率；站点接入请求字段为 name、platformType、baseUrl、可选 fxRate（缺省 "7"）。仅请求体缺少 fxRate 属性时按默认 7（1 USD = 7 CNY）保存并记 source=onboarding_default；显式提供 fxRate（包括 null、空串、空白）必须为正值十进制，0、负数或非数值均返回 400 validation_error 且不落库，合法显式值记 source=configured。站点与首个站点汇率版本（site_fx_version）在同一事务保存；追加版本只追加不覆盖，同一站点生效区间不重叠、生效时间单调，记录生效时间、操作者、来源和原因。缺少有效站点汇率版本时，需要站点汇率的价格版本发布与计价返回待配置并阻断，不回退 7。Sub2API 首期仅保留禁用占位，不验证、不发起请求，不可在界面或接口创建可同步站点。本文中「实例」与「站点」同义；业务 API 统一使用 siteId。

一个站点可绑定多个授权连接，每条连接独立保存授权主体、凭证引用、到期时间、读取范围、能力、最近校验时间与同步进度。同一站点可以同时有管理员和普通用户连接。普通用户模式只探测本人接口，禁止尝试全站读取。用户可见范围取源站授权与本地组织权限的交集。

连接主体以 probe 从源站读到的真实主体为准。创建时手填的 principalRef 只是预期绑定：probe 的真实主体与之冲突时返回 409 principal_mismatch，不写入能力/计量快照、不更新最近验证时间（此前未成功验证的连接随后同步返回 409 probe_required）；未手填时，probe 成功后把真实主体回填到连接。同步使用最新 probe 的真实主体作为个人作用域，并再次校验手填绑定是否冲突（冲突返回 409 principal_mismatch）；源站账号变更须新建连接。

| 平台与授权方式 | 首期状态 | 身份及费用 | 可用明细和限制 |
|---|---|---|---|
| New API 管理员 PAT | 首期可用 | user:read 与 log:read，按授权读取账号；分组与渠道权限按实际探测 | /api/log/ 和 /api/log/export，不要求 Root |
| New API 个人 PAT | 首期可用 | profile:read 读取 /api/user/self 的 id、quota、used_quota、request_count | usage:read 读取 /api/log/self 与 /api/log/self/stat。/api/log/self/export 受站点开关与时间范围限制 |
| New API 个人扩展 | 首期可选；当前切片探针标记 not_supported | wallet:read 按需读取 /api/user/topup/self 与 /api/subscription/self | 充值、订阅单列，不与用量混加；仅持模型调用 Key 时 /api/log/token 只返回有限近期记录，不作为首期授权方式 |
| Sub2API 管理员 | 后续参考（首期禁用，未验证） | 受限管理密钥用 x-api-key，或管理员 JWT。优先授予受限只读权限 | /api/v1/admin/usage 与 /api/v1/admin/usage/stats，按策略实测 |
| Sub2API 普通用户 | 后续参考（首期禁用，未验证） | 本人授权的 Bearer JWT，/api/v1/user/profile 读取身份与余额 | /api/v1/usage 与 /api/v1/usage/stats，按 api_key_id 过滤。认证过期暂停，支持正式续期机制的站点经授权续期，否则提醒重新授权 |
| Sub2API 调用 Key | 后续参考（首期禁用，未验证） | /v1/usage 返回该 Key 可见的额度或套餐信息、按日和模型汇总等 | 汇总可能不齐，限监控与核对，不伪造逐笔明细，不自动出具逐笔账单 |

普通用户在 New API 的「安全与访问 → 访问令牌」选择个人资料和用量的查看权限。凭证新建或轮换时校验真实主体，账号变更须另建连接。个人连接不能浏览源站用户池、其他用户账单或管理渠道。Sub2API 个人 JWT 与 New API PAT 的生命周期不同；后续阶段未验证可持续授权前仅支持临时查询，禁止保存登录密码或复用浏览器 Cookie。首期只启用 New API 管理与个人 PAT，Sub2API 行仅保留后续参考。

### 04.2　分账与重复采集

- 整账号模式适合一个上游账号对应一个下游。拆分模式要求每个下游独占一个或多个调用 Key，通过站点、源账号引用、Key 引用（如 New API 的 token_id 或 Sub2API 的 api_key_id）和生效时间归属，不保存调用密钥明文作匹配。两种模式在同一账号同一时段互斥。分组用于匹配价格。
- 示例：同一上游账号 42 下，Key 101 分配给甲，102 分配给乙。甲只能看 101 的消费，不能看 102 或整个账号的余额。两人共用 101 且无其他可靠标识时，只做账号级核对，不猜测归属。未绑定的 Key 进入待分配。
- 共享账号的钱包余额归资源持有人，不能复制给各下游。下游看到自己的预付余额，独占的 Key 剩余额度另列。订阅剩余量、现金余额、累计费用、Key 限额不可混加。
- 同一站点、源账号、时间窗可由管理连接与个人连接分别采集，但同一记录按站点内容指纹去重，只计一次。完整同步替换未结算事件及清理被取代的 preview 事件时，按连接可见范围执行：管理连接覆盖整站，个人连接只覆盖本人账号（主体未知时只覆盖本连接此前发布的事件），不得删除其他账号已采集或预览数据。切换来源前比较完整时间窗的笔数、费用与覆盖范围。个人日志展示 ID 不稳定，不在事件唯一键中加入连接 ID。若 A 站转发至 B 站，A 的销售与 B 的采购分开标记，不能把两端消耗都计为下游销售。
- 连接能力分别标识身份、钱包、逐笔日志、统计、导出、Key 归属、分组和计价依据。完整明细、仅汇总、近期记录、待重新授权分别呈现，缺少某项能力不影响其他已授权查询。历史不完整或主体无法确认时暂停受影响区间的自动记账。
- 覆盖证明按连接/账号可见范围计算：只有整站管理连接的 published 同步完整覆盖查询窗口 [from,to) 才证明站点 complete；个人连接只证明本人账号（列入 provenAccounts），站点为 partial；管理连接只覆盖部分窗口仍为 partial；仅有 preview 的窗口为 unverifiable，无同步为 no_data，适配器不可用为 unavailable。未采集账号或窗口不得呈现为已证明的零消费。

### 04.3　费用归一化与适配器边界

适配器分别负责检测能力、读取账号和余额、分窗获取明细/导出与统计、读取分组与计价参考、识别 Key 归属线索、解析费用，并把源站错误映射为统一语义。核心统一事件使用平台无关字段：event kind（消费/退款/其他）、源账号引用与 Key 引用（不透明字符串）、group、model、event_time、charge（计量值或多币种金额，可空）、倍率、计费来源、数据完整性、源记录 ID/指纹/重复序号及来源连接。计量字段允许为空，禁止用零填补缺值。核心事件与 usage_event 不落 New API 专有业务列（如 type、quota、quota_per_unit、token_id、other 等），平台原始字段只存隔离的 source_record_evidence 证据表。

适配器对结构/字段校验错误只返回通用描述，不携带平台字段名；完整性证据由适配器上报，覆盖证明由核心按连接/账号可见范围组合，个人连接覆盖不等同整站覆盖。

New API 由适配器内部解析 quota、quota_per_unit、日志 type 与 other 的 JSON 倍率字段并归一化，具体口径见第 05.1 节；type 2/6 等类型码只在适配器内映射，缺值与零分开。Sub2API 首期未实现、未验证，下列字段仅作为后续参考，不构成本期契约或验收依据：total_cost、actual_cost、rate_multiplier、billing_type、subscription_id 和 group_id。常规按倍率路径的 actual_cost 已计入倍率，不能再乘一次或套用 New API 的 quota_per_unit。total_cost 也不自动等于厂商目录价。后续接入前须先验证原币、套餐抵扣及余额变动，再决定合同基数；套餐用量不得直接认作现金支出；平台未提供换汇依据时使用明确约定的合同汇率，缺失则待核对。

M0 调整为：仅验证 New API 管理与个人 PAT 真实只读核对（含同站两个个人账号严格隔离、个人与管理连接同时接入同一账号只计一次、同账号两个 Key 分别归属不同下游、个人导出关闭时分页验证、只有汇总或有限近期记录时禁止逐笔出账、跨站点相同数字 ID 不串账）、伪适配器隔离与平台占位禁用契约验证（核心不修改即可走通业务流程，禁用 New API 适配器后核心仍可运行并正确提示平台不可用，Sub2API 占位不发起请求）以及站点汇率验证（默认 7、可改、非法值拒绝、缺少有效汇率阻断、版本追加不回溯）。Sub2API 账号 JWT 失效后补采缺口、两套平台各取一笔真实消费核对等真实接口验证移至后续阶段，不纳入首期 M0 通过条件。

源码依据：new-api 子模块 65e80c796 下 middleware/access_token_routes.go、controller/user.go、controller/log.go、model/log.go 等；设计依据 8542c9d 为该提交的祖先，个人统计按 user_id 限定等差异由 M0 对部署版本核对。Sub2API 参考 Wei-Shaw/sub2api 默认分支 backend/internal 下的 server/routes/user.go、admin.go、gateway.go、server/middleware/admin_auth.go、handler/usage_handler.go、handler/gateway_handler.go、handler/dto/types.go 与 service/billing_service.go；当前本地无 Sub2API 源码与实例，未验证，实际部署版本需后续另行确认。

### 同步和对账校验

以下为平台无关同步规则，示例使用 New API 适配器；New API 的 type、quota 等平台字段由适配器归一化为 event kind 与 charge，不进入核心契约。

1. 按实例、授权范围和固定时间窗同步。建议每 5 分钟拉取，滚动复查最近 48 小时，关账前复查完整账期。事件时间统一以 UTC 存储和比较，业务日默认上海时区，窗口为左闭右开 [from, to)。New API 源站时间戳为整秒且查询结束秒含端点：适配器以 floor(from) 作为 start，以 (to - 1 tick) 的整秒作为 end（to 为整秒时 end = to - 1，to 非整秒时 end = floor(to)），再按 [from, to) 过滤，避免亚秒边界漏采。当前切片不读取源站最大跨度、不自动切窗（后续完善）；超限窗口由源站拒绝（WindowRejected）时阻断并记录，不发布完整结果。分页 p 从 1 起，page_size 最大 100。
2. 同一源账号串行导出。数据先写暂存区，完成标志、行数、区间都正确才原子发布并推进进度。中断、限流（429）、末行失败或缺失时保留上个成功版本，退避重试。避免以分页总数或 HTTP 200 判定成功。
3. 事件身份采用规范内容指纹加同窗重复序号：指纹含账号、Key、分组、模型、事件种类、事件时间（UTC 秒）、计量数量、币种、标准金额、倍率与计费来源等，不含计量单位 U、连接 ID、展示 ID 或 request_id；U 变化、管理/个人连接同时采集同一记录或重复探测都不会造成重复计入，U 仅作计价输入。当前切片保留事件首次入库时的计量快照，重探测后的 U 不重算已入库事件（历史逐事件 U 回溯待后续）。完整窗口重采时，按本连接可见范围整体替换未结算事件：管理连接覆盖全站，个人连接只覆盖本人账号（主体未知时只覆盖本连接此前发布的事件），不删除其他账号数据；被完整同步取代的 preview 事件也按同一范围清理；消失的未结算事件移除，变化且未结算的替换为新版本。已结算事件保留原样；其中缺失记 missing_on_resync，稳定源记录 ID 可匹配的内容变化记 changed_on_resync（管理连接可用真实日志行 ID；个人连接展示 ID 不稳定，不作为源记录 ID），迟到新事件记 late_event；待处理调整按 (站点、事件、类型、对账单) 去重，不改变原账单或 ledger。无稳定源记录 ID 的已关账事件内容变化无法识别为同一记录变更：旧事件与已确认账单保持原样并记 missing_on_resync，变化内容作为新的未结算事件插入（落在已确认期间再记 late_event）；后续预览仍可能计入，不承诺不再产生新的待结算记录。保留完全相同的合法多条事件，不按 request_id 合并。
4. 按来源、日期、账号比对消费类事件（New API 为 type=2 的 quota）与同条件统计。用户名变更时以源账号引用（New API 为 user_id）归属，用户名仅作检索辅助。退款类事件（New API type=6）单列核对。统计与明细可能同源，不能证明没有漏记。结合额度快照、充值、管理调额、订阅变化复核，无法解释的差异需要财务确认。
5. 埋点监控最后成功时间、源站留存边界、日志缺口、权限失效、无匹配价格、未决退款和邮件失败。消费记录关闭、历史已清理或覆盖无法验证时标明影响区间，禁止把缺失视作零消费。
6. 覆盖证明按连接/账号可见范围计算：站点 complete 仅由整站管理连接的 published 同步完整覆盖 [from,to) 证明；个人连接只证明本人账号（provenAccounts），站点为 partial；管理连接只覆盖部分窗口仍为 partial，仅有 preview 为 unverifiable，无同步为 no_data，适配器不可用为 unavailable。未采集账号或窗口不得计为已证明的零消费；对账预览对客户在期间内有生效归属的站点追加 coverage_partial / coverage_unverifiable / coverage_missing / coverage_unavailable 站点级 blocker，存在 blocker 不得确认。

## 05　定价与结算

**先确定计价基数，再定折扣。** 源站扣量可能已经包含源站倍率。每个实例和分组必须签认基数口径及生效时间，实际采样核对后才开放自动结算。

| 口径 | 计算 | 使用条件 |
|---|---|---|
| 源站扣量结算 | 原始扣量 ÷ 当期每单位额度 × 合同汇率 R合 | 合同直接按源站扣量，销售系数固定为 1 |
| 标准价折扣 | 已核实的标准美元金额 × 合同汇率 R合 × 对应折扣系数 | 有历史价表和完整计费项，或经核验的等价标准金额 |

不默认反推倍率。缓存命中、写入、图片、音频、按次计费和套餐扣减等如无法还原合同基数，转人工核对。只有约定美元基数时才使用合同汇率结算，人民币基数不再换汇；站点默认汇率 7 只是接入初始值，不是缺少汇率时的兜底。折扣以系数保存，2 折为 0.20。每条计算保留高精度十进制，按合同和币种汇总后四舍五入到分，分摊尾差使明细与合计一致。

平台采购成本、平台给分销商的供货价、分销商给下游的销售价分别配置。各自先按归属、实例、生效时间筛选，再按分组内模型特价、分组默认价、显式合同兜底价匹配。同级冲突禁止发布，缺价不能默认原价。按事件实际 group 和 model 匹配，空组、自动路由别名未核实则待处理。超范围使用单独报警。价格变更只产生新版本。价格版本发布时按 valid_from 解析并固定 R合（fx_policy=site 取站点有效汇率版本，fixed 取显式值；follow_source 固定策略，在事件时点按可证 R源 快照解析）；站点汇率变更只影响之后新发布/生效的价格版本，已发布价格版本、rated_line 与已确认/已关账账单不回溯。缺少有效站点汇率版本时阻断并提示待配置，不回退 7。具体规则见 05.1。

**验算示例**　下游远山，两个实例本地 user_id 都为 42。以下假设标准金额已核实，合同固定汇率 7（站点默认汇率同为 7）。

| 来源与分组 | 标准美元 | 采购 / 供货 / 销售系数 | 平台采购 | 分销商应付 | 下游应付 |
|---|---:|---|---:|---:|---:|
| A · GPT 组 | 100 | 0.10 / 0.15 / 0.20 | ¥70 | ¥105 | ¥140 |
| B · Claude 组 | 50 | 0.23 / 0.26 / 0.30 | ¥80.50 | ¥91 | ¥105 |
| 合计 | 150 | | ¥150.50 | ¥196 | ¥245 |

平台毛利 ¥45.50，分销商毛利 ¥49。若 A 的源站已按 2 折扣了等值 20 美元，直接按扣量结算为 ¥140，再乘 0.20 会错收成 ¥28。若 A 发生可确认的标准金额 10 美元退款，按原价版本冲减下游 ¥14、分销商应付 ¥10.50。未确认的上游成本返还独立跟踪。

- 消费 type=2 计入候选，退款 type=6 关联原交易，校验累计退款上限，无法唯一匹配则挂起。错误、登录、系统日志不作为消费，充值和调额单列。不得仅凭请求号决定退款关系。
- 预付为默认业务模式。分别维护分销商与下游的资金流水，充值须凭证和审核，已确认消费结转、退款、调账均追加记录。可用金额为已入账余额扣除未结冻结额。余额不足只告警，不承诺源站自动停用。
- 客户单只显示销售口径，分销结算单显示供货口径，平台内部毛利另算。缺采购价仅阻断相关利润确认，缺供货或销售价则阻断对应结算。
- 结算以覆盖证明为前提：站点覆盖非 complete 时对账预览以站点级 coverage_* blocker 阻断（见 06）；站点 complete 仅由整站管理连接 published 同步完整覆盖 [from,to) 证明，个人连接只证明本人账号。
- 已确认/已关账账单不重算；无稳定源记录 ID 的已关账事件内容变化只保证旧账单与 ledger 保持原样、差异可追溯（旧事件记 missing_on_resync，变化内容作为新的未结算事件插入，落在已确认期间再记 late_event），变化内容会进入后续预览/结算，确认前须人工核对调整清单；当前预览不会仅因存在 pending 调整而自动阻断，不承诺不再出现新的待结算记录。

### 05.1　汇率、实际分组倍率与合同价

**区分金额与汇率来源**　源站扣量折美元用于核对，源站展示金额用于复现界面，合同结算金额用于收付款。站点接入时配置的默认结算汇率（初始 7，1 USD = 7 CNY）只服务于合同定价，不改变源站展示；源站显示设置变动不应自行改变合同。

| 字段 | 证据与处理 |
|---|---|
| Q、U | 消费事件原始 quota、发生时实例 quota_per_unit，由 New API 适配器解析。U 必须为正。确认美元额度制后，D = Q ÷ U 为扣量美元等值 |
| R源 | /api/status 的 usd_exchange_rate。仅用于源站展示与核对；除非合同显式 fx_policy=follow_source，否则不得作为合同汇率。CNY 模式显示 D × R源，USD 模式显示 D。CUSTOM 和 TOKENS 按各自配置单独展示，不把界面数字当美元。按时间保存快照（site_status_snapshot） |
| R站 | 站点默认结算汇率，按 site_fx_version 版本追加保存。base/quote 默认 USD/CNY；接入站点时默认 7、可改，须为正值十进制；记录 rate、生效时间、操作者、来源（onboarding_default 或 configured）与原因。生效区间不重叠、生效时间单调、不覆盖旧版本 |
| G | 日志 group 为实际使用分组的依据。常规文本日志 other.group_ratio 已是生效倍率，other.user_group_ratio 为专属倍率线索，-1 表示未命中专属倍率。命中时专属值替代普通值，两者不连乘 |
| R合 | 按价格版本的 fx_policy 解析：site 在价格版本发布时按 valid_from 取发布时已存在的有效 R站 版本并固定，记录 site_fx_version_id；fixed 固定为显式 fxRate；follow_source 固定策略、不预置数值汇率，按事件时点可证的 R源 快照解析并写入 rated_line，快照缺失则阻断。人民币计价不换汇。缺少有效站点汇率版本时阻断待配置，不回退 7 |
| F | 对应合同的销售、供货或采购系数。每层独立计价，不能把三层系数相乘 |

**源站计算顺序**　relay/helper/price.go 的 HandleGroupRatio 先解析自动路由实际组，再查用户所属组与实际使用组的专属倍率，否则取普通倍率。service/text_quota.go 常规文本计费已经将有效倍率计入 quota。service/log_info_generate.go 记录倍率。controller/misc.go 暴露当前计量配置，controller/billing.go 的人民币显示分支在扣量换算后使用汇率。异步任务、特殊费用及不同版本需分别验证。以上顺序只用于核对源站展示与原始扣量，合同金额按 R合 计算。

**计算约束**

1. 合同按实扣时，人民币结算 = D × R合。G 已在 Q 中，禁止重复乘 G。G 缺失时可核对原始扣量，但依赖倍率的计算须挂起。
2. 合同按标准价时，人民币结算 = 已核实标准美元金额 × F × R合。优先用当期价表和完整用量明细。仅在确认所有计费项都线性应用同一 G、无最低扣量或舍入偏差且 G 大于零时，可按约定用 D ÷ G 还原源站倍率前金额。该金额未必等于厂商标准价。无法核实时禁止自动还原。
3. G 为零不做除法，保留零值并核实免费政策。缺失、专属倍率冲突、未知单位或历史配置不明时，阻断受影响的计算。仅影响源站展示的 R源 缺失不阻断已固定 R合 的 fixed 或 site 合同；缺少有效站点汇率版本时阻断需要站点汇率的价格版本发布与计价，不回退 7；follow_source 缺少事件时点可证 R源 快照时阻断。
4. 每实例保存配置原值、采集时间、确认生效区间、证据来源。/api/status 只反映当前配置。同步发现变化时，两次采样之间的生效时点需核实，历史回填不可直接套今天的参数；R源 快照或变更生效时点无法证明事件时点取值时，follow_source 阻断。每条账单记录 Q、U、G、R源（如有）、R合、F、价格版本、fx_policy、site_fx_version_id 或 fx_source、原币金额、公式和结果。已关账不重算。
5. 站点汇率只追加新版本，只影响之后新发布/生效的价格版本；已发布价格版本、rated_line 与已确认/已关账账单的金额、汇率与版本引用不回溯。默认 7 仅是站点接入初始值，不是缺失时的兜底值。适配器解析日志 other 的 JSON 字符串，只提取白名单计价字段，缺值与零分开处理；当前 New API 适配器已按此解析 `group_ratio`、`user_group_ratio` 等倍率字段并由本地适配器测试覆盖，真实源站行为仍待 M0 核对。平台明细并排展示源站金额、合同金额和差异原因，下游仅展示合同允许的字段。

**M0 对照验算**　假设倍率前 100 美元，U = 500000，普通组倍率 0.5，专属倍率 0.2，源站汇率 7.3，站点默认汇率 7，合同 fixed 汇率 7。

| 检查项 | 预期值 |
|---|---:|
| 实际倍率及原始扣量 | 0.2，10000000 quota |
| 源站扣量美元等值 | 20 美元 |
| 源站人民币展示（R源=7.3，仅展示/核对） | ¥146 |
| follow_source 实扣结算（事件时点快照 R源=7.3） | ¥146 |
| fixed 实扣结算（合同固定 7） | ¥140 |
| site 实扣结算（发布时按站点汇率 7 固定） | ¥140 |
| 标准金额已核实，独立按 2.5 折销售、fixed 结算 7 | ¥175 |
| 取消专属倍率后新请求按普通倍率，fixed 结算 7 实扣 | 50 美元，¥350 |
| 缺少有效站点汇率版本（site 策略） | 阻断并提示待配置，不回退 7 |

回归检查应覆盖同一用户跨组、自动路由、专属倍率为零、月中改倍率或汇率、跨实例不同 U、按原交易参数退款、缺失历史快照。源站汇率从 7.3 变为 7.5 后，相同新消费的源站人民币显示变为 ¥150，follow_source 新事件按新时点快照结算，fixed 与已发布 site 版本仍为 ¥140，历史原单保持不变；follow_source 缺少事件时点快照时阻断。站点汇率从 7 改为 7.2 后，已发布价格版本仍按 7 固定（¥140），之后新发布/生效的价格版本按 7.2 固定（¥144），已确认/已关账账单不变；缺少有效站点汇率版本时不回退 7。

## 06　账单与发送

自选起止日期、实例和分组生成预览，支持跨实例合并并保留来源小计。预览可以重叠。正式结算在事务中锁定事件及结算方向，生成版本快照并记账，同一事件同一方向只允许结算一次。自选周期如果覆盖已结事件就显示已有单号，不能二次扣款。已确认账单不可修改，差错用关联调整单处理。账单与发送快照保存价格版本、fx_policy、R合 及站点汇率版本引用；确认或关账后不因站点汇率变更重算，重发沿用原账单快照。

预览须检查客户在 [from,to) 内有生效归属（且未被 siteIds 过滤）的每个站点的覆盖：只有整站管理连接的 published 同步完整覆盖 [from,to) 才为 complete；非 complete 时对站点追加站点级 blocker（partial → coverage_partial、unverifiable → coverage_unverifiable、no_data → coverage_missing、unavailable → coverage_unavailable；已有该站点事件级 coverage_* blocker 时不重复追加），对账单 coverage 相应为 partial / unverifiable / unavailable / complete。任何 blocker 存在时 confirm 返回 409 statement_has_blockers，不得确认。

~~~mermaid
flowchart TD
  A["周期结束或手工生成"] --> B{"覆盖、归属、价格均通过？"}
  B -->|否| C["待核对并提示原因"]
  C --> A
  B -->|是| D["生成草稿及明细快照"]
  D --> E["财务确认或按已批准规则自动确认"]
  E --> F["事务记账并创建发送任务"]
  F --> G{"邮件结果"}
  G -->|成功| H["记录回执"]
  G -->|明确失败| I["限次重试"]
  G -->|结果未知| J["查询回执或人工核对"]
~~~

订阅按下游配置已验证邮箱、时区、日周月、发送时间、上一个完整周期、分组范围、格式、启停。示例为每月 1 日 09:00 发送上个自然月。默认人工确认后自动发送，允许经审批的无异常账期自动确认。未确认、来源缺失、收件人变更未验证时暂停并通知运营。日周报告可仅汇总，不重复触发月度记账。

邮件正文为摘要，明细默认采用短期授权下载，支持 CSV，导出防公式注入。以账单版本、收件人、模板和发送目的去重。重发须记录原因，失败重试不再记账。演示与测试仅投本地邮件接收器。

## 07　数据和接口最小契约

| 实体 | 核心字段或唯一性 |
|---|---|
| site | platformType（首期仅 newapi）、name、baseUrl、状态、计量配置、当前有效站点汇率版本引用 |
| site_fx_version | id、site_id、base_currency、quote_currency、rate（decimal > 0）、effective_from、source（onboarding_default / configured）、created_by、created_at、reason；只追加不覆盖（append-only），同一站点生效区间不重叠、生效时间单调 |
| connection | 站点 ID、授权方式、授权主体（principalRef，真实主体以 probe 为准）、凭证引用、到期时间、权限探测结果、最近校验时间、同步进度 |
| capability | 站点或连接、能力键（identity、accounts、usage.detail、usage.export、usage.stats、groups、pricing.reference、channel_map、wallet、keys）、状态（available / missing_permission / not_supported / disabled / error）、探测版本与时间、统一错误语义 |
| meter_version | 站点、计量单位/配置、生效区间、采集时间、证据来源 |
| distributor / member / customer | 组织、角色、所属分销商、下游档案 |
| source_account / source_key / assignment | 站点 ID + 不透明源账号引用 + 可选不透明 Key 引用，归属生效和失效时间，数据库排斥重叠 |
| grant / price_version | 授权范围、价目层级、主体、实例、组、模型、基数、系数、生效区间；price_version 另存 fx_policy（site / fixed / follow_source）、fx_rate、site_fx_version_id、fx_source、固定 R合 及发布时解析依据 |
| sync_window / usage_event | 来源窗口、版本、完整性；usage_event 仅平台无关字段：event kind、源账号/Key 引用、group、model、event_time、charge（计量或多币种金额，可空）、倍率、计费来源、完整性、源记录 ID/指纹/重复序号；不落 New API 专有业务列 |
| site_status_snapshot | 站点、采集时间、版本、计量配置快照（当期每单位额度 U、计量与显示单位）、R源（仅源站展示/核对）、原始响应证据引用；平台专有字段仅保留在证据层 |
| source_record_evidence | 站点/连接、同步窗口、源记录 ID、平台原始字段（隔离存储）、指纹、采集时间；仅适配器证据层使用，不进入核心契约 |
| balance_snapshot / rated_line | 采集时间、额度、事件、归属版本、价格版本；rated_line 另存 fx_policy、R源（如有）、R合、site_fx_version_id、fx_source、全部公式输入与结果 |
| statement / statement_line / ledger_entry | 方向、期间、版本、事件分配、原单引用、幂等业务号、币种和金额、覆盖状态与 blockers；确认/关账后不回溯 |
| subscription / outbox / audit | 验证邮箱、周期、任务去重键、回执、操作者和变更摘要 |

实体表为设计最小契约；当前开发切片以单文件 JSON 状态存储实现同语义模型，生产持久化方案待后续（见 08）。

业务 API 从当前会话推导组织权限（设计目标）。以下路径统一带 /v1，时间为带时区 ISO 8601，金额为十进制字符串，写操作接受 Idempotency-Key，同键不同参数返回 409。当前开发切片操作者取 X-Operator-Id 请求头（缺省为内置管理员），尚无登录与组织权限校验。接口与响应只使用平台无关字段，平台差异与错误由适配器映射；本文中「实例」与「站点」同义，接口统一使用 siteId，价格版本输入使用 fxPolicy 与 fxRate。

| 操作 | 本期状态 | 输入 | 输出 |
|---|---|---|---|
| POST /v1/sites | 已实现 | name、platformType（首期仅 newapi）、baseUrl、可选 fxRate（仅缺少该属性时缺省 "7"；显式 null、空串、空白等非法） | siteId、name、platformType、baseUrl、fxVersionId、fxRate、fxVersion{id、siteId、rate、baseCurrency、quoteCurrency、effectiveFrom、source、createdBy、createdAt、reason}、adapterStatus、createdAt、createdBy；非法汇率 400 validation_error，平台不可用（含 Sub2API）422 platform_not_available，不落库且不发起源站请求 |
| GET /v1/sites/{id}/fx-versions | 已实现 | 路径参数站点 ID | 数组（按 effectiveFrom 升序）：id、siteId、rate、baseCurrency、quoteCurrency、effectiveFrom、source、createdBy、createdAt、reason |
| POST /v1/sites/{id}/fx-versions | 已实现 | rate、effectiveFrom、reason | 新增的 MapFx（字段同 GET 元素，source=configured）；effectiveFrom 须晚于该站点最新版本，否则 409 fx_effective_from_not_monotonic；仅影响之后新发布/生效的价格版本，不回溯已发布价格版本、rated_line 与已确认/已关账账单 |
| POST /v1/connections | 已实现 | siteId、name（可选）、authMode（admin / personal）、credential、principalRef（可选，预期主体） | connectionId、siteId、name、authMode、principalRef、credentialLast4、createdAt、createdBy、lastProbeAt、lastProbeAvailable；不发起源站请求；principalRef 只是预期绑定，以 probe 实际主体为准 |
| POST /v1/connections/{id}/probe | 已实现 | 连接 ID（路径参数） | connectionId、siteId、platform（实现响应字段，与站点 platformType 区分）、adapterAvailable、available、version、authMode、principalRef、meter{unitsPerCurrency、displayMode、displayCurrency、sourceFxRate、sourceCurrency、quoteCurrency、capturedAt}、capabilities[{name、status、detail}]（status 为 available / missing_permission / not_supported / disabled / error）、errors[{code、message、capability}]、lastVerifiedAt |
| POST /v1/customers/{id}/assignments | 已实现 | siteId、accountId、keyId（可选）、validFrom、validTo（可选） | assignmentId、customerId、siteId、accountId、keyId、validFrom、validTo、createdAt、createdBy；冲突 409 assignment_conflict |
| POST /v1/prices | 已实现 | partyId、layer（sale / supply / purchase）、siteId、group、model、basis（source_deduction / standard_price）、factor、fxPolicy（site / fixed / follow_source）、fxRate（仅 fxPolicy=fixed 时接受且必填）、validFrom | priceVersionId、partyId、layer、siteId、group、model、basis、factor、fxPolicy、fxRate（解析后的 R合；site/fixed 为数值，follow_source 为 null）、siteFxVersionId（site 时）、fxSource（site / fixed / source_site）、validFrom、createdAt、createdBy；site 无有效汇率版本 422 fx_not_configured，fixed 缺正 fxRate 422 fx_rate_required，basis 不合规 422，同键 validFrom 非严格递增 409 price_version_conflict；follow_source 缺事件时点快照在对账预览以 source_fx_snapshot_missing 阻断 |
| GET /v1/usage | 已实现 | customerId、siteId、group（或 groupId）、model、eventKind、from、to、cursor、limit（可选） | items（eventId、siteId、customerId、accountRef、keyRef、group、model、eventKind、eventTime、charge{quantity、unitsPerCurrency、currency、amount}、standardUsd、multiplier、billingSource、completeness、settlementEligible、needsReview）、nextCursor、asOf、coverage{status、asOf、sites[{siteId、status、adapterAvailable、lastSuccessAt、reason、siteComplete、provenAccounts[]}]} |
| POST /v1/statements/preview | 已实现 | customerId、direction（sale / supply）、from、to、siteIds（可选）、groups（可选） | 草稿对账单：statementId（同 previewId）、customerId、direction、from、to、revision=1、status=draft、currency=CNY、totalAmount、totals{amount、lineCount}、lines[]、blockers[{code、message、eventId、siteId、detail}]（含事件级与站点级 coverage_* blocker）、excludedSettledEventIds、coverage（complete / partial / unverifiable / unavailable）、siteFilter、groupFilter、createdAt、createdBy、expiresAt；lines[] 保存公式输入、汇率、版本引用和金额 |
| POST /v1/statements/{id}/confirm | 已实现 | revision、basis | statementId、statementNo、status、revision、currency、totalAmount、confirmedAt、basis、confirmedBy、ledgerIds；revision 不匹配、预览过期、存在 blockers（statement_has_blockers）、已确认或事件已结算返回 409 |
| PUT /v1/customers/{id}/subscription | 设计预留，本期未实现 | recipients、timezone、frequency、sendAt、scope、enabled | nextRun、verificationState（当前切片无该路由） |

上表为设计最小契约；除标注外已在当前开发切片实现。当前切片另实现 `GET /v1/platforms`、`GET /v1/sites`、`GET /v1/sites/{id}`、`GET /v1/sites/{id}/syncs`、`GET /v1/connections/{id}`、`POST /v1/connections/{id}/sync`、`GET /v1/prices`、`GET /v1/customers/{id}/assignments`、`GET /v1/statements/{id}`、`GET /v1/adjustments`。

覆盖语义：`complete` 只由整站管理连接 published 且完整覆盖查询窗口 [from,to) 的同步证明；个人连接 published 只把本人账号列入 `provenAccounts`，站点状态为 `partial`；管理连接只覆盖部分窗口仍为 `partial`；仅有 preview 为 `unverifiable`，无同步为 `no_data`，适配器不可用为 `unavailable`。整体 `coverage` 取站点级最差；未采集账号/窗口不得呈现为已证明零消费。对账预览对客户在期间内有生效归属的站点非 `complete` 时追加 `coverage_partial` / `coverage_unverifiable` / `coverage_missing` / `coverage_unavailable` 站点级 blocker，存在 blocker 不得确认。

授权主体：连接创建时的 `principalRef` 只是预期绑定；probe 从源站读到的真实主体优先，手填与真实主体冲突返回 409 `principal_mismatch`（不写入能力/计量快照、不更新最近验证时间），未手填时 probe 成功后回填真实主体；同步使用最新 probe 的真实主体并复核手填绑定冲突（冲突同样返回 409 `principal_mismatch`）。

业务 API 与探测结果使用第 04 节的统一错误语义；平台专有路径、原始错误正文与内部字段不进入响应字段，适配器只返回统一错误分类和映射后的安全说明。请求体缺失、不是合法 JSON 或内容类型不受支持时，同样返回统一错误信封（invalid_request）。

## 08　实施顺序与验收

| 阶段 | 可演示结果 | 必过检查 |
|---|---|---|
| M0 真实数据验证 | New API 管理/个人 PAT 只读接入，伪适配器隔离与站点汇率契约验证，选一个已知下游的一天 | 管理 PAT 权限、导出尾行、分组、余额、退款及标准基数与源站逐笔核对；个人 PAT 能力边界与本人范围；伪适配器走通核心且禁用 New API 后正确降级；Sub2API 占位禁用、不发起请求；站点汇率默认 7、可改、非法值拒绝、缺少有效汇率阻断、版本追加不回溯；Sub2API 真实验证移至后续阶段 |
| M1 多实例只读工作台 | Compose 启动，平台建分销商，分销商选下游看真实日志 | 两台同 ID 不串账，跨组织查详情和导出被拒，单站离线不显示零；个人连接预览/替换不删除其他账号数据，覆盖按连接/账号范围展示；核心接口与页面无平台专有字段；Sub2API 不可启用 |
| M2 报价与对账 | 版本化分组折扣、模型覆盖、跨站对账和 CSV；价格版本按 fx_policy 固定 R合 | 算例为 ¥245，跨日调价不重算旧单，漏窗、缺价、退款待核对均拦截；非 complete 覆盖阻断对账确认（个人连接仅 partial，整站管理完整覆盖后才可确认）；站点汇率变更只影响之后新发布/生效的价格版本，已发布价格版本不回溯；缺有效站点汇率或 follow_source 缺事件时点快照时阻断 |
| M3 结算与邮件 | 双向结算、预付资金、确认、冲销、订阅和回执 | 并发确认只扣一次，重发不扣款，迟到记录不改旧账，邮件隔离；站点汇率变更不回溯已确认/已关账账单 |
| M4 试运行 | 与人工账并行一个完整周期 | 逐项解释差异，演练令牌轮换、断点恢复和备份还原后再开自动确认 |

**首轮决策**　优先找一笔已知标准价和源站实扣的真实调用，确定不同组的结算基数。再确定是否需要由管理服务强制限制源站调用。后者如有需要，单独评审最小写权限、回滚与审计。只读版不持有写权限。Sub2API 接入与真实验证待取得源码/实例后另行评审，首期不发起请求。

**现状与依据**　本文为设计方案。当前仓库已实现适配器隔离、New API 只读适配器、站点汇率、站点接入页面，以及连接/账号可见范围覆盖、主体校验与通用结构错误说明等开发切片（`src/`、`tests/`、`web/`）：本地开发/测试阶段验证（当前本地测试输出：`dotnet test` 62 通过、`web` 的 `npm test` 67 通过，`dotnet build` 与 `vite build` 成功）；这些是本地验证，不是生产、CI 或真实站点验证。尚未连接生产实例，真实 M0 核对未执行，待受控 New API 测试实例及管理员、个人 PAT 提供后进行，届时核对部署版本差异以及个人统计按 user_id 限定等行为。当前持久化为单文件 JSON 状态切片，生产持久化方案、登录与组织权限、邮件等完整系统级功能仍待后续。已确认/已关账账单不回溯；无稳定源记录 ID 的已关账内容变化只保证旧账单不改、差异可追溯，变化内容可能作为新的待结算事件出现（见 04、05），当前预览不会仅因存在 pending 调整自动阻断。Sub2API 本地无源码/实例，仅保留禁用占位与后续参考，未实现、未验证、不发起请求。new-api 子模块（提交 65e80c796；设计依据 8542c9d 为其祖先，差异由 M0 实测校验）用于开发核对与更新（git submodule update --remote，升级前评审），不修改上游源码、不作为运行依赖。源码核对入口为 new-api 下 middleware/access_token_routes.go、service/access_token_scope.go、middleware/auth.go、controller/log.go、model/log.go、model/user.go、router/api-router.go，以及本仓库 src/、tests/、web/。
