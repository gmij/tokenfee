# TokenFee — 适配器隔离与站点汇率（SF-1830cb7b v1 后端切片）

基于 .NET 11（SDK 11.0.100）的最小纵向切片：可运行、可测试的后端，覆盖已确认需求 SF-1830cb7b v1 的 AC-1～AC-8 中**后端可自动化**的部分，以及 TC-01～TC-12 中对应后端用例。前端位于 `web/`，设计文档位于 `docs/`；本 README 只描述后端切片（`src/`、`tests/`）的实现、契约与验证方式。

## 1. 架构与依赖方向

端口-适配器（Ports & Adapters）：

```
TokenFee.Core                平台无关领域模型、端口、状态存储、应用服务、计价/汇率/对账/确认/幂等
   ▲            ▲            ▲
   │            │            │
Adapters.NewApi  Adapters.Sub2Api  Adapters.Testing
   ▲            ▲            ▲
   └────────────┴────────────┴── TokenFee.Api（ASP.NET Core 组合根，唯一出现平台注册名的地方）
```

- `src/TokenFee.Core`：只依赖 BCL，不引用任何 Adapters、ASP.NET Core 或 EF Core（由架构测试断言）。包含：
  - 端口：`ISourceAdapter.ProbeAsync`、`IUsageReader`、`IAccountReader`、`IGroupCatalogReader`、`IPricingReferenceReader`、`IChannelMapReader`、`IWalletReader`（`Abstractions/Common.cs`）。
  - 平台无关事件契约：`NormalizedUsageEvent`（账号/Key 引用、分组、模型、事件种类 Consume/Refund/Other、时间、计量 charge、标准金额、倍率、计费来源、待核对标记；原始载荷仅放隔离的 evidence 表）。
  - 领域服务：`SiteService`（站点 + 汇率版本）、`ConnectionService`/`ProbeService`（连接、能力快照）、`AssignmentService`（归属）、`PricingService`（价格版本与汇率策略）、`SyncService`（同步完整性/去重/调整清单）、`UsageQueryService`、`StatementService`（对账预览、确认、幂等）。
  - `Persistence/BillingStore.cs`：单写入者事务存储（见第 3 节）。
- `src/TokenFee.Adapters.NewApi`：只读 New API 适配器（PAT Bearer 认证、路径白名单 GET、HTTP 状态 + 业务 `success` + 响应结构三重校验、NDJSON 导出末行校验、分页回退、type 2/6 与 `other.group_ratio`/`user_group_ratio` 仅在适配器内映射、源站错误正文不透传仅输出统一映射消息）。基线为 `new-api` 子模块当前提交 `65e80c796`：管理接口/管理导出返回真实日志行 `id`（稳定，作为可选的源记录 ID 仅供核心做变更识别）；个人日志/导出会按页/导出重排展示 `id`（不稳定，不使用）。事件去重始终由核心按规范内容指纹 + 同结果出现序号（内容键）完成，源记录 ID 不进入内容键。查询窗口为 UTC 半开区间 `[from,to)`，源日志时间为整秒且源查询结束秒包含端点：适配器以 `floor(from)`、`floor(to − 1 tick)` 作为 `start_timestamp`/`end_timestamp`，并在返回后按 `[from,to)` 再过滤（`to` 为非整秒时不会漏掉 `floor(to)` 秒的记录，`from` 为非整秒时不会多算该秒内早于 `from` 的记录）。
- `src/TokenFee.Adapters.Sub2Api`：禁用占位。`PlatformType = "sub2api"`、`DefaultStatus = NotImplemented`，不持有任何 HTTP 客户端；所有方法抛 `NotSupported`；注册表保留条目但 `Resolve` 返回空，站点创建/连接/同步被拒绝。
- `src/TokenFee.Adapters.Testing`：`FakeSourceAdapter`，只实现 Core 端口，无任何平台专有字段/路径。用于隔离验证、导出关闭回退、跨站/多连接/多 Key、失败保留等集成测试。
- `src/TokenFee.Api`：组合根，`TokenFeeServiceCollectionExtensions` 注册适配器与配置（`Adapters:Disabled`、`Adapters:EnableFake`、`TokenFee:DataFile`、`TokenFee:PreviewTtlMinutes`），`ApiEndpoints` 映射 `/v1` 最小 API。

## 2. 目录结构

```
tokenfee.sln
src/
  TokenFee.Core/            Abstractions, State, Persistence, Services
  TokenFee.Adapters.NewApi/ NewApiAdapter.cs
  TokenFee.Adapters.Sub2Api/Sub2ApiAdapterPlaceholder.cs
  TokenFee.Adapters.Testing/FakeSourceAdapter.cs
  TokenFee.Api/             Program.cs, ApiEndpoints.cs, TokenFeeServiceCollectionExtensions.cs
tests/TokenFee.Tests/       xUnit：架构/适配器夹具/API 集成/并发幂等/仓库基线
new-api/                    git submodule，只读核对，不作为运行依赖
```

## 3. 持久化选型与 PostgreSQL 切换位置

选用**自包含单文件 JSON 状态存储 + 原子替换**（`src/TokenFee.Core/Persistence/BillingStore.cs`），不引入外部数据库依赖，保证在当前离线环境可还原、构建、运行：

- 所有顶层写操作在进程内 `SemaphoreSlim` 下针对深拷贝状态执行；成功后写临时文件并原子替换；失败/异常丢弃副本（事务语义）。
- 幂等写（`ExecuteIdempotentAsync`）：同一 scope+`Idempotency-Key` 且请求哈希相同 → 重放已存响应；参数不同 → 409；2xx 响应与状态变更在同一事务落盘；4xx 不落库。嵌套的服务读写通过 `AsyncLocal` 事务作用域共享同一工作副本。
- 并发/重复确认只记账一次：确认在单一串行事务里检查状态、revision、过期、blockers 与账本唯一性（`(eventId, direction)`），并为每条 line 追加唯一 ledger 记录。测试用并发 HTTP 请求验证同 key 并发只产生一笔、不同 key 并发只有一个对账单成功。
- **限制**：单进程单写入者，不支持多实例共享同一数据文件；`Idempotency-Key` 记录永久保留；PAT 以明文存于状态文件/内存（最小切片，无密钥托管）。
- **切换 PostgreSQL**：业务服务只依赖 `BillingStore.ReadAsync/WriteAsync/ExecuteIdempotentAsync` 与 `AppState` 模型。把 `BillingStore` 提取为接口，在 `src/TokenFee.Core/Persistence`（或新增 Infrastructure 项目）用 EF Core + Npgsql 实现同一接口：状态表对应 `State/StateModels.cs` 中的实体，事务用数据库事务 + 串行化/行锁，幂等键与账本 `(eventId, direction)` 加唯一约束，`ApiEndpoints` 与领域服务不变。

## 4. 启动

```powershell
# 在仓库根目录；默认监听 http://localhost:5080（Properties/launchSettings.json）
dotnet run --project src/TokenFee.Api
# 或显式指定地址
dotnet run --project src/TokenFee.Api --urls http://localhost:5080
# 健康检查
curl http://localhost:5080/health
```

默认状态文件：`src/TokenFee.Api/data/tokenfee-state.json`（相对 ContentRoot；已加入 `.gitignore`）。可用配置覆盖：

```powershell
$env:TokenFee__DataFile = 'C:\temp\tokenfee-state.json'
$env:TokenFee__PreviewTtlMinutes = '30'
# 禁用 New API 适配器（核心仍启动，New API 站点/连接标记不可用，历史账单可查）
$env:Adapters__Disabled__0 = 'newapi'
# 仅用于本地演示：额外注册伪适配器（platformType = fake）
$env:Adapters__EnableFake = 'true'
```

默认只注册 `newapi` 与 `sub2api`（未实现占位）。`POST /v1/sites` 只允许 `platformType = newapi`；`sub2api` 返回 422 `platform_not_available`（提示后续阶段支持）；受限/禁用的适配器同样返回 422。

## 5. 测试

```powershell
dotnet build tokenfee.sln
dotnet test tokenfee.sln
# 仅测试项目（当前 62 个用例，全部通过，见交付报告）
dotnet test tests/TokenFee.Tests/TokenFee.Tests.csproj
# 按类别筛选
dotnet test tests/TokenFee.Tests/TokenFee.Tests.csproj --filter 'FullyQualifiedName~NewApiAdapterTests'
dotnet test tests/TokenFee.Tests/TokenFee.Tests.csproj --filter 'FullyQualifiedName~ArchitectureTests'
```

测试全部使用受控 HTTP 夹具（`NewApiFixture`）、`FakeSourceAdapter` 与可注入的 `TestClock` 固定时钟，不连接真实站点；`ApiFactory` 使用独立临时数据文件并替换 `IClock`/`ISourceAdapter` 注册。

### TC 覆盖（后端可自动化部分）

| 用例 | 测试位置 |
|---|---|
| TC-01 伪适配器隔离/核心契约无平台字段 | `CoreFlowApiTests.TC01_*`、`ArchitectureTests`（Core 不引用 Adapters/API，Core 源码与公开契约无平台专有 token，API 输出递归检查禁用字段） |
| TC-02 禁用 New API 后降级 | `DegradationAndPlaceholderTests.TC02_*`（重启后使用同一数据文件、`Adapters:Disabled:0=newapi`） |
| TC-03 管理 PAT 只读探测与导出同步 | `NewApiAdapterTests.AdminProbe_*`、`AdminSync_*`、`AdminReaders_*`、`NewApiApiIntegrationTests.TC03_*`（M0 真实实例实测未做，见第 8 节） |
| TC-04 个人 PAT 范围与缺权限 | `NewApiAdapterTests.PersonalProbe_*`、`PersonalSync_*`、`AdminProbe_MissingLogPermission_*`、`NewApiApiIntegrationTests.TC04_*`（缺权限连接在核心层即被拦截，不发起采集请求）、`CoverageAndScopeTests.TC04_ProbedRealPrincipal_*`（probe 真实主体优先、手填冲突 409 `principal_mismatch`、缺省时回填真实主体） |
| TC-05 导出完整性与失败保留 | `NewApiAdapterTests.ExportFailures_*`（末行缺失/计数不符/success:false/429/截断/忙/500/权限失效）、`SyncAndStatementApiTests.TC05_*`；边界与错误信息：`NewApiAdapterTests.ExportAndPagination_HonorHalfOpenSubSecondWindowBounds`、`ExportFailure_DoesNotEchoRawSourceMessage`、`Probe_BusinessFailure_DoesNotEchoRawSourceMessage`、`NewApiApiIntegrationTests.TC05_RawSourceErrorMessages_AreNotEchoedInProbeOrSyncResponses` |
| TC-06 导出关闭回退分页 | `NewApiAdapterTests.PersonalExportDisabled_*`、`AdminExportEndpointMissing_*`、`AdminExportDisabledBusinessResponse_*`、`SyncAndStatementApiTests.TC06_*` |
| TC-07 跨站同 ID、多连接、多 Key、关账后重采 | `SyncAndStatementApiTests.TC07_*`、`ResyncIntegrityApiTests`（未关账窗口整体替换、源站内容变化重采、`changed_on_resync`、U 变化重采、双连接不同计量重采）、`NewApiApiIntegrationTests.TC07_NewApiAdmin_ChangedAfterClose_*`、`CoverageAndScopeTests.TC07_*`（双个人连接 A 预览/B 发布不互删、个人覆盖仅 partial 并阻断对账确认、部分窗口管理同步仍 partial、整站管理同步后才 complete） |
| TC-08 Sub2API 首期不可用 | `DegradationAndPlaceholderTests.TC08_*`（API 拒绝、无站点/同步/账单、占位无网络客户端、预置 sub2api 站点同步被拒） |
| TC-09 站点汇率默认 7 与校验 | `SiteFxApiTests.TC09_*`（API 层：属性缺省 → 7；显式 `null`/空串/空白/0/负数/非数值 → 400 且不落库；7.2 与追加单调校验）、`SiteFxApiTests.SiteService_DistinguishesExplicitNull_FromAbsentFxRateField`（服务层区分缺省与显式 null） |
| TC-10 汇率变更不回溯 | `PricingFxApiTests.TC10_*` |
| TC-11 合同汇率策略与缺失快照 | `PricingFxApiTests.TC11_*` |
| TC-12 子模块与仓库基线 | `RepositoryBaselineTests.TC12_*`（`.gitmodules`、gitlink 160000 指向 `65e80c796`、无 vendored New API 源码副本）；**文档部分由文档任务负责，不在本测试内断言** |
| 额外：并发确认只记账一次、幂等重放/冲突、预览过期/revision | `ConcurrencyAndIdempotencyApiTests` |
| 额外：统一错误信封（畸形 JSON/空 body/非 JSON Content-Type 等框架绑定错误） | `ErrorHandlingApiTests` |

## 6. 最小 API 契约（统一 `/v1`）

- 金额/十进制字段一律为十进制字符串；时间为 ISO 8601（输出 UTC）；错误统一 `{ "error": { "code", "message", "details" } }`。领域/校验错误使用各自错误码（如 `validation_error`、`not_found`、`capability_unavailable`）；畸形 JSON、空 body、非 JSON Content-Type 等框架绑定失败也返回同一信封，`code = "invalid_request"`（状态 400；Content-Type 不被接受时为 415），不落库、不产生副作用。
- 所有 POST 写操作支持 `Idempotency-Key` 请求头：同键同参重放原响应，同键不同参 409 `idempotency_key_conflict`。
- 操作者取 `X-Operator-Id` 请求头，缺省 `platform-admin`，写入站点/汇率/价格/连接/对账单。
- 无鉴权/租户体系（最小切片），生产接入前需补。

| 方法与路径 | 说明 |
|---|---|
| `GET /v1/platforms` | 已注册平台及状态：`available`/`disabled`/`not_implemented`/`unknown` |
| `POST /v1/sites` | `{ name, platformType, baseUrl, fxRate? }`；**仅当请求体缺少 `fxRate` 属性**时使用默认 `"7"`（source=`onboarding_default`）；只要提供了该属性（包括显式 `"fxRate": null`、空串、空白、0、负数、非数值），就必须是 >0 的十进制值，否则 400 `validation_error` 且站点与汇率版本均不落库（显式 null 不会被当作缺省）；站点与首个汇率版本同一事务；201 `{ siteId, fxVersionId, fxRate, fxVersion, ... }` |
| `GET /v1/sites`、`GET /v1/sites/{id}` | 站点列表/详情，含 `adapterAvailable`、`adapterStatus`、`availabilityReason`（禁用后仍可查，标记不可用） |
| `GET /v1/sites/{id}/fx-versions` | 按 `effectiveFrom` 升序返回数组 `{ id, rate, effectiveFrom, source, createdBy, reason, ... }` |
| `POST /v1/sites/{id}/fx-versions` | `{ rate, effectiveFrom, reason }`，追加版本（source=`configured`）；`effectiveFrom` 必须严格大于最新版本（否则 409 `fx_effective_from_not_monotonic`），不覆盖旧版本 |
| `POST /v1/connections` | `{ siteId, name?, authMode: "admin"|"personal", credential, principalRef? }`；不发起网络请求；响应只返回 `credentialLast4`，不回显凭证；`principalRef` 为可选的手填预期主体，实际以 probe 从平台读到的真实主体为准（见 probe 行） |
| `POST /v1/connections/{id}/probe` | 输出 `platform、version、meter{unitsPerCurrency, sourceFxRate, ...}、capabilities[{name,status,detail}]、errors[{code,message,capability}]、lastVerifiedAt`，并持久化能力/计量/源站汇率快照。真实主体（`principalRef`）以平台返回值为准：手填 `principalRef` 与 probe 真实主体冲突 → 409 `principal_mismatch`，不写入快照、不更新最近验证时间；未手填时 probe 成功后把真实主体回填到连接。`errors[].message` 为通用映射消息，同样不透传源站错误正文 |
| `POST /v1/connections/{id}/sync` | `{ from, to }`（UTC 半开区间 `[from,to)`）；需先 probe；能力不足时核心直接 409 `capability_unavailable` 不调用适配器；返回 `status`：`published` / `preview_unverifiable` / `failed`，含 `coverageNotes、insertedCount、error、previousSuccess、affectedRange、adjustmentIds`；`error.message`（以及同步历史中的 `errorMessage`）只含平台无关的统一映射消息，不透传源站错误正文 |
| `GET /v1/sites/{id}/syncs` | 同步版本历史（成功/预览/失败及原因、受影响区间） |
| `POST /v1/customers/{id}/assignments` | `{ siteId, accountId, keyId?, validFrom, validTo? }`；整账号与独占 Key 模式在同一站点/账号/重叠时段互斥；同 key 同账号重叠或整账号与 Key 重叠 → 409 `assignment_conflict`；不同 Key 可归属不同客户 |
| `GET /v1/customers/{id}/assignments` | 客户归属列表 |
| `POST /v1/prices` | `{ partyId, layer: "sale"|"supply"|"purchase", siteId, group, model, basis: "source_deduction"|"standard_price", factor, fxPolicy: "site"|"fixed"|"follow_source", fxRate?, validFrom }`；缺/未知 basis → 422；`source_deduction` 要求 factor=1（否则 422 `factor_must_be_one`）；`site` 在发布时按 `validFrom` 解析站点汇率版本并固定（无有效版本 → 422 `fx_not_configured`，不回退 7）；`fixed` 必须给正 `fxRate`（否则 422 `fx_rate_required`）；`follow_source` 发布时 `fxRate` 为空，计价时取事件时点可证的源站汇率快照；同 key 的 `validFrom` 必须严格递增（否则 409 `price_version_conflict`） |
| `GET /v1/prices` | 按 `partyId/layer/siteId/group/model` 过滤查看已发布（不可变）价格版本及固定汇率/版本引用 |
| `GET /v1/usage` | 过滤 `customerId, siteId, group/groupId, model, eventKind, from, to, cursor, limit`；返回 `{ items, nextCursor, asOf, coverage: { status, asOf, sites[] } }`；`coverage.sites[]` 含 `{ siteId, status, adapterAvailable, lastSuccessAt, reason, siteComplete, provenAccounts[] }`。`complete` 只由整站管理连接窗口全覆盖的 `published` 同步证明；个人连接只证明本人账号（列入 `provenAccounts`），站点为 `partial`；items 只含平台无关字段；**不返回**渠道、IP、原始错误、`other` 原文或任何平台专有字段 |
| `POST /v1/statements/preview` | `{ customerId, direction: "sale"|"supply", from, to, siteIds?, groups? }`；按归属 + 事件时点价格 + 固定/源站汇率计算 RatedLine；已结算（同方向）事件排除并列入 `excludedSettledEventIds`；未决事件进入 `blockers`（缺价 `price_missing`、退款 `refund_pending_review`、事件级覆盖不可证 `coverage_unverifiable`、follow_source 缺快照 `source_fx_snapshot_missing`、缺计量 `meter_missing`、缺标准金额 `standard_amount_missing` 等）；此外对客户在期间内有生效归属的每个站点检查覆盖，站点覆盖非 `complete` 时追加站点级 blocker（`coverage_partial` / `coverage_unverifiable` / `coverage_missing` / `coverage_unavailable`）；返回 draft 对账单（`revision=1`，`expiresAt = now + TTL`，`coverage` 为 `complete`/`partial`/`unverifiable`/`unavailable`） |
| `POST /v1/statements/{id}/confirm` | `{ revision, basis }`；校验存在/未确认/未过期/`revision` 匹配/无 blockers/事件未在同方向结算；成功写入唯一 ledger 并返回 `statementNo、ledgerIds`；失败：409 `statement_already_confirmed` / `preview_expired` / `revision_conflict` / `statement_has_blockers` / `event_already_settled`；确认后无修改入口 |
| `GET /v1/statements/{id}` | 对账单详情（含 lines 的全部公式输入、汇率、版本引用、金额；confirmed 后不变） |
| `GET /v1/adjustments` | 调整清单（`customerId/siteId/statementId` 过滤）：`late_event`、`missing_on_resync`、`changed_on_resync`，状态 `pending` |

响应示例的字段命名均为 camelCase。`POST /v1/statements/preview` 返回 201，其他查询 200，创建 201。

## 7. 关键业务规则

- **站点汇率**：`site_fx_version` 只追加；`effectiveFrom` 严格递增，区间 `[effectiveFrom_i, effectiveFrom_{i+1})` 不重叠；source 仅 `onboarding_default`（创建站点请求体**缺少** `fxRate` 属性时的默认 7）、`configured`（显式提供或追加）；显式 `fxRate: null` 与空串/0/负数/非数值一样被拒绝，不生成站点或汇率版本；记录操作者、创建时间、原因、原币 USD/目标币 CNY。
- **价格版本固定汇率**：`site`/`fixed` 在发布时把 `R合`、`siteFxVersionId`、`fxSource` 固化到价格版本；之后站点汇率追加不影响旧价格版本、旧 RatedLine、已确认账单。只有新发布的价格版本才用新汇率解析。`follow_source` 不存固定汇率，计价时取事件时点之前最近一次探测到且 `sourceFxRate > 0` 的源站汇率快照；找不到即 `source_fx_snapshot_missing` 阻断，绝不回退 7。
- **计价公式**：`source_deduction`：`baseUsd = charge.quantity / charge.unitsPerCurrency`，`amount = baseUsd × factor(=1) × R合`；`standard_price`：`baseUsd = standardUsd`，`amount = baseUsd × factor × R合`。金额用 `decimal`，每条 line 按 `AwayFromZero` 四舍五入到分，合计为 line 之和。`R合` 由价格版本的 `fxPolicy` 固定或按事件时点快照解析。倍率 `G` 只作为证据/展示保留（New API 已计入源站扣量），不重复相乘。
- **同步完整性**：适配器只有在导出末行 `success:true` 且 `data.count` 与实际日志行数一致（或分页完整）时才返回 success；核心先校验，再在单个事务里发布：新版本 `published`（成功）或 `preview`（回退分页，覆盖 `unverifiable`）或 `failed`（保留上一成功版本、不写入任何事件，记录错误码/原因/受影响区间）。失败/429/末行缺失/计数不符/截断不会发布或覆盖旧数据。
- **去重内容键与归属**：事件身份 = 规范内容指纹（账号、Key、分组、模型、事件种类、事件时间、原始计量数量/币种、标准美元金额、倍率、计费来源、待核对标记等） + 同结果内相同指纹的出现序号；按站点隔离。**计量单位 `unitsPerCurrency`（U）是计价输入，不进入指纹**：同一源记录由管理连接与个人连接分别观察、或重新 probe 后 U 变化，都映射到同一内容键只计一次；跨站点相同数字 ID/相同指纹因站点隔离不合并；完全相同且合法的多条事件通过序号保留。可选的稳定源记录 ID（New API 管理日志/导出的真实行 `id`；个人接口的展示 `id` 不稳定，不使用）只用于识别“同一记录内容变化”，不进入内容键。
- **未关账窗口整体替换 / 已关账不改**：完整同步（`published`）时，在该连接可见范围内（管理连接 = 整站；个人连接 = 本人账号，principal 未知时仅限本人连接曾发布的事件），窗口 `[from,to)` 内**未结算**（无任何 ledger）的旧事件按新结果整体替换：内容键相同的保留，内容变化/消失的旧版本删除或替换为新版本，新事件插入，因此未关账期间源站内容变化后重采不会产生新旧两份重复计费；窗口内**已结算**事件不可变。同一可见范围规则也用于清除被完整同步取代的 `preview` 事件：管理连接发布可替换整站窗口内的预览数据，个人连接发布只替换本人账号的预览数据，**不会删除其他个人账号的预览事件**（已测试：A 个人连接预览、B 个人连接发布后 A 的预览事件仍保留且仍为 `unverifiable`）。已关账且无稳定 ID 的内容变化边界见第 8 节。已结算事件若源站内容变化（同一稳定源记录 ID）生成 `changed_on_resync` 调整；若在新同步中缺失生成 `missing_on_resync`；新出现的、落在已确认对账期间的事件生成 `late_event`；待处理调整按 `(站点, 事件, 类型, 对账单)` 去重；调整不改变原账单与 ledger。
- **半开窗口与秒级源时间**：核心窗口为 `[from,to)`；源日志时间为整秒且源查询结束秒包含端点。New API 适配器查询 `start_timestamp = floor(from)`、`end_timestamp = floor(to − 1 tick)`，再在映射后按 `[from,to)` 过滤；因此 `to` 为非整秒（如 `01:00:00.500Z`）时会包含 `floor(to)` 秒（`01:00:00`）内满足 `< to` 的记录，`from` 为非整秒时不会多算该秒内早于 `from` 的记录，整秒时 `to` 恰为下一边界不会包含 `created_at == to` 的记录。导出与分页回退使用同一组边界。
- **错误信息隔离**：适配器把源站 HTTP 状态、业务失败、导出失败与结构错误映射为核心错误码和平台无关的统一消息；源站错误正文（`message` 原文/响应体）不会透传到 probe、sync 或 syncs 响应；结构校验错误消息也不再携带平台字段名（如 `quota`、`created_at`、`type`、`user_id`、`token_id` 等），只用通用描述，细节不进入响应（原始事件载荷仅写入隔离的 evidence 表，不通过 `/v1/usage` 等接口输出）。
- **覆盖范围（连接/账号可见范围）**：`complete` 只由**整站管理连接**的 `published` 完整同步且其窗口覆盖查询 `[from,to)` 证明；个人连接的 `published` 只证明其本人账号（`principalRef` 列入 `provenAccounts`），站点状态只能是 `partial`；管理连接只覆盖部分窗口也仍是 `partial`；仅有 `preview`（回退分页）覆盖为 `unverifiable`；无同步为 `no_data`；适配器不可用为 `unavailable`。`coverage.sites[]` 暴露 `siteComplete` 与 `provenAccounts`。查询整体覆盖取站点级最差。未采集账号/窗口不会被呈现为“已证明的零消费”。
- **对账预览的覆盖阻断**：preview 对客户在 `[from,to)` 内有生效归属（且未被告 `siteIds` 过滤掉）的每个站点计算同一覆盖；若站点非 `complete` 且该站点尚无事件级 `coverage_*` blocker，则追加站点级 blocker：`partial` → `coverage_partial`、`unverifiable` → `coverage_unverifiable`、`no_data` → `coverage_missing`、`unavailable` → `coverage_unavailable`；对账单 `coverage` 相应为 `partial`/`unverifiable`/`unavailable`/`complete`。任何 blocker 存在时 confirm 返回 409 `statement_has_blockers`。因此只有个人连接覆盖时（即使本人账号数据已到齐）也不能自动确认；需由整站管理连接对该期间完成完整同步。
- **归属**：整账号归属与独占 Key 归属在同一站点/账号、时间重叠时互斥；`AttributeCustomer` 以事件发生时刻的生效区间判定，转移保留历史。
- **确认幂等/并发**：同 `Idempotency-Key` 并发确认重放同一响应；不同 key 并发确认同一事件仅一个成功，另一个 409；ledger `(eventId, direction)` 唯一，使同方向事件只结算一次；不同方向（sale/supply）各自独立。
- **授权主体校验**：probe 从平台读到的真实主体优先于手填 `principalRef`；手填值与之冲突时 probe 返回 409 `principal_mismatch`，不写入能力/计量快照、连接保持未验证（随后 sync 返回 409 `probe_required`）；未手填时 probe 成功后把真实主体回填到连接；sync 使用最新 probe 的真实主体作为个人作用域，并再次校验手填绑定是否冲突（冲突返回 409 `principal_mismatch`）。源站账号变更须新建连接。

## 8. 已实现范围、未验证假设与限制

### 已实现（后端可自动化部分）
- Core 平台无关领域、端口、文件事务存储；架构测试证明 Core 无 Adapters/API/EF 引用且源码/公开契约无平台专有 token。
- New API 只读适配器（管理 PAT：`/api/status、/api/user/、/api/log/、/api/log/stat、/api/log/export、/api/group/`；个人 PAT：`/api/status、/api/user/self、/api/log/self、/api/log/self/stat、/api/log/self/export`）；禁止写请求；显式路径白名单；凭证只出现在 Authorization 头且不记录日志。
- 适配器能力探测、计量快照（`quota_per_unit`→`unitsPerCurrency`、`usd_exchange_rate`→`sourceFxRate`、显示模式）、源站汇率快照用于 follow_source。
- Sub2API 占位类与注册表条目；创建/连接/同步拒绝且不发起网络请求。
- 站点汇率版本（默认 7、可改、append-only、单调不重叠）、价格版本三种 fx 策略、对账预览/确认/账本幂等/并发唯一、调整清单、最小 API 与测试。

### 未验证假设 / 未执行
- **没有连接真实 New API 实例**：所有 New API 行为由 `tests/TokenFee.Tests/NewApiFixture.cs` 按子模块 `65e80c796` 的 controller/model 源码（`/api/status`、`/api/user/`、`/api/log/`、`/api/log/stat`、`/api/log/export`、`/api/log/self*`、`/api/group/`、`/api/user/self`、PageInfo、Log 字段）模拟；M0 的真实实例实测（真实 PAT 权限、导出末行、版本差异、个人统计 user_id 限定等）**未做**。需求已确认 M0 需要受控实例，目前未提供。
- **没有 Sub2API 源码/实例**：首期仅占位，未实现也未验证其接口。
- **没有运行 UI/E2E/真实浏览器检查**：前端位于 `web/`；本切片只提供后端契约与自动化测试。
- **文档基线**：`docs/` 更新由文档任务负责；TC-12 的文档评审部分不在本仓库测试中断言。
- **New API 读取端口中的可选能力**：`IPricingReferenceReader`（`/api/pricing`）、`IChannelMapReader`（`/api/channel/`，为避免渠道密钥风险未实现）、`IWalletReader` 已定义端口但适配器返回 `NotSupported`；探针报告 `not_supported`。`/api/log/self/export` 与 `/api/log/export` 只在安全只读路径内调用。
- **余额/钱包视图**：TC-07 文字提到的余额视图未纳入本次最小 API 契约，未暴露 `/v1/wallet`。归属仅通过 usage 与对账单验证。
- **standard_price 基数**：New API 日志不产生已核实标准美元金额，`standard_*` 计价在 New API 事件上会进入 `standard_amount_missing` blocker（需后续价表/核实流程）；伪适配器可提供 `standardUsd` 以覆盖公式。
- **退款（type 6）与未知类型**：适配器分别映射为 `refund` / `other(+待核对)`；对账预览对退款、待核对事件只产生 blocker（`refund_pending_review` 等），不自动结算、不做原交易关联。
- **计量单位 U 的时点与重采**：事件归一化使用同步时该连接最近一次 probe 快照的计量单位（`unitsPerCurrency`）。U 是计价输入，**不进入**去重指纹/内容键：重新 probe 导致 U 变化后重采同一内容不会重复入账；内容键相同的既有事件保留原存储的 U，不因重采重新定价；未关账事件在源站内容变化被整体替换时，新版本使用替换同步时最近 probe 的 U（因此“先改 U 再改内容”时替换版本按新 U 计价，见 `ResyncIntegrityApiTests.DualConnections_*`）。历史逐事件的计量版本精确回溯未做。
- **变更识别、已结算判定与无稳定 ID 的边界**：`changed_on_resync` 依赖稳定源记录 ID（New API 管理日志/导出的真实行 `id`；伪适配器可在测试中提供）。若**已结算**事件没有稳定源记录 ID（例如最初由个人连接写入，个人展示 id 不稳定未被采用），源站内容变化无法识别为“同一记录变更”，只能按旧事件缺失处理：旧事件及其已确认账单保持原样并生成 `missing_on_resync` 调整；变化后的内容会作为一条**新的未结算事件**插入，若落在已确认期间还会生成 `late_event` 调整。该新事件不并入旧账单、不修改旧 ledger，但它会作为普通未结算事件出现在后续预览中——若人工后续对包含它的新对账期间确认，仍可能被单独计费。因此这条路径只承诺“旧账单不被改写、差异可在调整清单追溯”，**不承诺不再产生新的待结算记录**；确认前应人工核对调整清单（当前 preview 的 blocker 不会仅因存在 pending 调整而自动阻断）。未关账（无 ledger）期间的内容变化由窗口整体替换处理，不会保留新旧两份。已结算判定为 ledger 任一方向存在记录：事件一旦在任一方向结算即视为已关账，不再被重采替换，差异只进调整清单。
- **安全**：PAT 明文存储于状态文件；API 无认证/授权；`Idempotency-Key` 记录不设过期；源站 URL 未做 SSRF 白名单校验（仅校验 http/https 且禁止重定向符号——HTTP 客户端配置 `AllowAutoRedirect=false`，适配器把 3xx 视为 `InvalidResponse`）。
- **测试环境备注**：本环境 `dotnet 11.0.100` 离线可还原（全部 NuGet 包来自本机缓存）。
