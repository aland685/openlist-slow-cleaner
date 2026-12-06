# OpenList 慢速清理器 — Agent 实现规格

> 用途：把这份文档交给另一个智能体，让它按规格从零实现、或继续维护本项目的 Docker/NAS 版。
> 文档描述的是**当前已经实现并验证过**的行为，包含数据模型、规则、接口、界面、构建和验收清单。

---

## 0. 一句话目标

在 Docker / NAS 上常驻运行，扫描 OpenList（115 网盘）目录，按规则生成待删队列，然后以**低频、慢速、可恢复**的方式删除广告和垃圾文件，并提供一个可视化的中文控制台。

核心原则：

- 先快照，后删除
- 默认只读，删除需要显式开启
- 遇到风控立即停止并持久化冷却
- 进程重启后队列不丢、不重复删
- 所有请求串行，限制频率

---

## 1. 技术栈与运行形态

| 项 | 选型 |
|---|---|
| 运行时 | .NET 8（LTS） |
| Web | ASP.NET Core Minimal API + 静态页面 |
| 前端 | 原生 HTML/CSS/JS，无构建步骤 |
| 容器 | 多阶段 Dockerfile，`linux/amd64` / `linux/arm64` |
| 部署 | docker compose，`restart: always` |
| 数据 | 挂载 `/data`，JSON 文件持久化 |

不依赖数据库、不依赖 Node、不需要图形界面。

---

## 2. 目录结构

```text
OpenList-Docker/
├── src/
│   ├── OpenList.Core/
│   │   ├── Api/OpenListClient.cs        # 登录、列目录、删除、超时与风控识别
│   │   ├── Delete/BatchDeleter.cs       # 单批删除、重试、超时核对
│   │   ├── Delete/DeleteQueue.cs        # queue.json 读写与状态机
│   │   ├── Index/IndexStore.cs          # index.json 读写、驱逐
│   │   ├── Models/AppConfig.cs          # 全部配置模型与默认值
│   │   ├── Models/FsItem.cs             # 快照条目
│   │   ├── Models/ManualRules.cs        # 手动广告/保护名单
│   │   ├── Models/QueueItem.cs          # 队列模型与状态常量
│   │   ├── Models/RuntimeState.cs       # state.json 模型
│   │   ├── Rules/RuleEngine.cs          # 广告判定、关键词、扩展名、保护规则
│   │   ├── Safety/Governor.cs           # 冷却、暂停、日/时/请求上限
│   │   ├── Safety/Journal.cs            # journal.jsonl 审计日志
│   │   ├── Services/Scanner.cs          # 只读扫描
│   │   ├── Services/Reviewer.cs         # 快照 → 队列
│   │   ├── Services/StatusService.cs    # 运行状态与唤醒信号
│   │   ├── AppRuntime.cs                # 组装所有组件、热更新配置
│   │   ├── CleanerEngine.cs             # 常驻主循环
│   │   ├── DataPaths.cs                 # 路径解析、环境变量覆盖
│   │   ├── JsonFile.cs                  # 原子 JSON 读写
│   │   └── AppLogger.cs                 # 内存 + 文件日志
│   ├── OpenList.Web/
│   │   ├── Program.cs                   # Minimal API 与 JSON 接口
│   │   ├── ApiRequests.cs               # keywords/manual/skip 请求体
│   │   ├── ConfigUpdateRequest.cs       # 设置页保存请求体
│   │   ├── CleanerHostedService.cs      # 启动常驻循环
│   │   └── wwwroot/index.html           # 控制台页面（单文件）
│   └── OpenList.Worker/                 # 可选：无 Web 的控制台版本
├── docker/
│   ├── Dockerfile
│   ├── Dockerfile.prebuilt
│   └── docker-compose.yml
├── docker-compose.yml
├── data/                                # 挂载卷
│   ├── config.json
│   ├── keywords.txt
│   ├── extensions.txt
│   ├── index.json
│   ├── queue.json
│   ├── state.json
│   ├── journal.jsonl
│   ├── manual.json
│   └── logs/openlist.log
├── .dockerignore
└── README.md
```

---

## 3. 配置模型

### 3.1 `data/config.json` 完整结构

```json
{
  "openlist": {
    "url": "http://192.168.0.30:33441",
    "username": "admin",
    "password": "***",
    "rootPaths": ["/115网盘/国产"],
    "requestTimeoutSeconds": 35,
    "minRequestIntervalMs": 1000
  },
  "scan": {
    "depth": 3,
    "delayMs": 1000,
    "incremental": true,
    "scanIntervalHours": 24
  },
  "delete": {
    "enabled": false,
    "batchSize": 5,
    "pauseSeconds": 15,
    "jitterSeconds": 5,
    "maxItemsPerRun": 30,
    "maxItemsPerHour": 60,
    "maxItemsPerDay": 200,
    "activeHours": ["02:00-06:00"],
    "maxRequestsPerHour": 80,
    "maxAttempts": 5
  },
  "safety": {
    "requireSnapshotBeforeDelete": true,
    "protectPhotoSets": true,
    "fakeShellMaxSmallVideos": 1,
    "protectDirNames": ["V", "P", "T", "照片", "图片", "视频", "相册", "图集"],
    "mainVideoMinMb": 100,
    "maxPromoVideoSizeMb": 55,
    "photoSetMinCount": 5,
    "photoSetMinTotalMb": 20,
    "singleImageProtectMb": 2,
    "cleanScatterFolders": true,
    "scatterMinFileCount": 5,
    "scatterMaxFileSizeMb": 55,
    "scatterAggressive": false,
    "scatterProtectSequentialImages": true,
    "deleteAllSmallFolders": true,
    "allSmallFolderMaxMb": 50,
    "allSmallFolderMinFiles": 1,
    "archiveMaxFileSizeMb": 100,
    "renameLargeFiles": false,
    "renameMinSizeMb": 100,
    "renameRemoveBracketCodes": false,
    "keywordsFile": "keywords.txt",
    "extensionsFile": "extensions.txt",
    "snapshotMinAgeMinutes": 10
  }
}
```

### 3.2 字段说明

| 字段 | 默认 | 范围 | 说明 |
|---|---:|---|---|
| `openlist.url` | - | http/https | OpenList 地址 |
| `openlist.requestTimeoutSeconds` | 35 | 5–180 | 读请求超时；写请求至少 120 秒 |
| `openlist.minRequestIntervalMs` | 1000 | 300–60000 | 请求最小间隔 |
| `scan.depth` | 3 | 0–20 | 扫描深度，根目录为 0 |
| `scan.delayMs` | 1000 | 200–60000 | 每个目录之间的等待 |
| `scan.incremental` | true | - | 目录 mtime 未变时复用旧子树 |
| `scan.scanIntervalHours` | 24 | 0.1–720 | 自动扫描间隔 |
| `delete.enabled` | false | - | 删除总开关 |
| `delete.batchSize` | 5 | 1–20 | 每次 `fs/remove` 最多几项 |
| `delete.pauseSeconds` | 15 | 1–3600 | 批间最小等待 |
| `delete.jitterSeconds` | 5 | 0–600 | 在等待上叠加随机抖动 |
| `delete.maxItemsPerRun` | 30 | 1–100000 | 单次进程生命周期上限 |
| `delete.maxItemsPerHour` | 60 | 1–100000 | 每小时上限 |
| `delete.maxItemsPerDay` | 200 | 1–1000000 | 每天上限 |
| `delete.activeHours` | `02:00-06:00` | - | 空数组表示全天 |
| `delete.maxRequestsPerHour` | 80 | 1–100000 | 每小时写请求上限 |
| `delete.maxAttempts` | 5 | 1–20 | 单项失败重试次数 |
| `safety.mainVideoMinMb` | 100 | 1–100000 | ≥ 此值视为正片，永不因广告词删除 |
| `safety.maxPromoVideoSizeMb` | 55 | 1–100000 | ≤ 此值才可能判为宣传视频 |
| `safety.singleImageProtectMb` | 2 | 0–100000 | 单张图片保护体积 |
| `safety.photoSetMinCount` | 5 | 1–1000 | 图集保护张数 |
| `safety.photoSetMinTotalMb` | 20 | 1–100000 | 图集保护总量 |
| `safety.fakeShellMaxSmallVideos` | 1 | 0–50 | 假套壳目录允许的小视频数 |
| `safety.scatterMinFileCount` | 5 | 1–1000 | 碎文件目录最少文件数 |
| `safety.scatterMaxFileSizeMb` | 55 | 1–100000 | 碎文件目录单文件上限 |
| `safety.scatterAggressive` | false | - | 碎文件目录激进模式 |
| `safety.deleteAllSmallFolders` | true | - | 小文件目录规则开关 |
| `safety.allSmallFolderMaxMb` | 50 | 1–100000 | 小文件目录单文件上限 |
| `safety.allSmallFolderMinFiles` | 1 | 1–100000 | 小文件目录最少文件数 |
| `safety.archiveMaxFileSizeMb` | 100 | 0–1000000 | 压缩包允许删除的最大体积，0 表示不限制 |
| `safety.renameLargeFiles` | false | - | 队列清空后自动净化大文件名 |
| `safety.renameMinSizeMb` | 100 | 0–1000000 | 只净化大于等于该体积的文件 |
| `safety.renameRemoveBracketCodes` | false | - | 同时移除【纯英文推广码】 |
| `safety.snapshotMinAgeMinutes` | 10 | 0–1440 | 快照建立后多久才允许删 |

### 3.3 环境变量覆盖

优先级：环境变量 > `config.json`。

| 变量 | 作用 |
|---|---|
| `OPENLIST_DATA` | 数据目录，默认 `/data` |
| `OPENLIST_CONFIG` | 配置文件路径，默认 `/data/config.json` |
| `OPENLIST_URL` | 覆盖地址 |
| `OPENLIST_USERNAME` / `OPENLIST_PASSWORD` | 覆盖账号 |
| `OPENLIST_ROOT_PATHS` | 分号分隔多个根路径 |
| `OPENLIST_DELETE_ENABLED` | 覆盖删除开关 |
| `OPENLIST_SCAN_INTERVAL_HOURS` | 覆盖扫描间隔 |
| `OPENLIST_MAX_ITEMS_PER_DAY` | 覆盖每日上限 |
| `OPENLIST_BATCH_SIZE` | 覆盖批大小 |
| `OPENLIST_ACTIVE_HOURS` | 分号/逗号分隔时段 |

> 使用面板设置时，不要在 compose 里设置这些连接类环境变量，否则面板保存的值会在重启后被覆盖。

---

## 4. 核心数据文件

### 4.1 `index.json`（扫描快照）

```json
{
  "version": 1,
  "createdAt": "2026-12-04T17:25:12+08:00",
  "depth": 3,
  "roots": ["/115网盘/国产"],
  "items": [
    {
      "path": "/115网盘/国产/xxx/a.mp4",
      "parent": "/115网盘/国产/xxx",
      "name": "a.mp4",
      "rootPath": "/115网盘/国产",
      "isDir": false,
      "size": 123456,
      "modified": "2026-12-01T12:00:00+08:00",
      "scanned": false,
      "truncated": false,
      "isAd": true
    }
  ]
}
```

字段：`scanned` 表示该目录是否已列过；`truncated` 表示因深度限制未展开。

### 4.2 `queue.json`

```json
{
  "version": 1,
  "items": [
    {
      "id": "uuid",
      "path": "/115网盘/国产/xxx/推广目录",
      "parent": "/115网盘/国产/xxx",
      "name": "推广目录",
      "isDir": true,
      "size": 12345678,
      "fileType": "小文件目录",
      "reason": "整棵子树 6 个文件，全部小于 50MB",
      "status": "pending",
      "attempts": 0,
      "nextAt": "2026-12-05T02:00:00+08:00",
      "createdAt": "2026-12-04T17:00:00+08:00",
      "deletedAt": null,
      "lastError": null
    }
  ]
}
```

状态：`pending`、`pending_review`、`done`、`failed`、`skipped`。

### 4.3 `state.json`

```json
{
  "paused": false,
  "cooldownUntil": null,
  "cooldownReason": null,
  "hardRisk": false,
  "lastScanAt": "2026-12-04T17:25:12+08:00",
  "deletedToday": 120,
  "dayKey": "2026-12-04",
  "deletedThisHour": 20,
  "hourKey": "2026-12-04 17",
  "requestsThisHour": 3,
  "requestHourKey": "2026-12-04 17",
  "consecutiveRiskHits": 0,
  "totalDeleted": 5000,
  "updatedAt": "2026-12-04T17:25:12+08:00"
}
```

### 4.4 `manual.json`

```json
{
  "adFolders": ["/115网盘/国产/手动广告目录"],
  "protectedFolders": ["/115网盘/国产/要保留的目录"]
}
```

保护优先：同一路径同时出现在两个名单时按保护处理。

### 4.5 `journal.jsonl`

每行一条：

```json
{"time":"2026-12-04T17:00:00+08:00","op":"DELETE","path":"/115网盘/国产/xxx.apk","result":"ok","batch":5,"message":null}
```

`result`：`ok` / `risk` / `error` / `timeout`。文件到 8MB 轮转为 `.1`。

### 4.6 `keywords.txt` / `extensions.txt`

- `keywords.txt`：一行一个关键词，`#` 开头为注释；与内置词库叠加。
- `extensions.txt`：`扩展名|1 删除 / 0 不处理 / 2 保护|说明`。加载后**替换**内置扩展名集合；`2` 的扩展名在任何规则之前直接保护。

---

## 5. 运行时架构

### 5.1 组件组装（`AppRuntime`）

```text
AppRuntime
├── DataPaths
├── AppLogger
├── AppConfig（唯一实例，所有组件共享引用）
├── RuleEngine(config, dataDir)
├── OpenListClient(config)
├── IndexStore(index.json)
├── DeleteQueue(queue.json)
├── Governor(state.json, config)
├── Journal(journal.jsonl)
├── StatusService
├── ManualRules(manual.json)
├── Scanner(config, client, rules, index, logger, status)
├── Reviewer(config, rules, index, queue, manual, client, logger, status)
├── BatchDeleter(config, client, queue, index, governor, journal, logger, status)
└── CleanerEngine(config, scanner, reviewer, deleter, queue, governor, index, status, logger)
```

**关键约束**：`AppConfig` 必须原地更新（`CopyFrom` 逐字段复制），不能整体替换实例。`RuleEngine` 持有 `config` 引用并读取 `config.Safety`，替换子对象会导致热更新失效。

### 5.2 状态机

```text
IDLE
  → SNAPSHOT（只读扫描）
  → REVIEW（生成队列）
  → DELETE（慢速分批删除）
  → COOLDOWN（风控/上限）
  → IDLE
```

### 5.3 主循环伪代码

```text
while not cancelled:
    if cooldown active:
        sleep(min(cooldown, 5min)); continue

    if review requested:
        if snapshot exists: REVIEW; continue

    if scan due (manual || no snapshot || interval elapsed):
        SNAPSHOT
        REVIEW
        continue

    if delete disabled: sleep 30s; continue
    if paused: sleep 60s; continue
    if outside activeHours: sleep 5min; continue
    if snapshot age < snapshotMinAgeMinutes: sleep; continue
    if queue empty: sleep 30s; continue

    DELETE loop:
        if delete disabled: stop
        if review/scan requested: stop and let outer loop handle
        slots = min(run, hour, day, request) remaining
        if slots <= 0: stop
        take up to batchSize items from same parent
        execute batch
        sleep pauseSeconds + random(0..jitterSeconds)
```

删除循环内部必须响应：
- 删除开关关闭
- 手动扫描请求
- 手动重算队列请求
- 风控冷却

---

## 6. 扫描 Scanner

- 只用 `POST /api/fs/list`，并发固定 1
- 从每个根路径开始 BFS，根深度 0
- 子目录深度 `depth + 1 <= scan.depth` 才入队，否则标记 `truncated`
- 每个目录之间等待 `scan.delayMs`
- 每 25 个目录保存一次 `index.json` 断点
- 增量复用：目录 `scanned=true`、服务端 mtime 未变、旧子树完整时，直接复制旧条目
- 任一根路径读取失败 → 本次快照不完整，抛出异常让主循环稍后重试
- **扫描阶段绝不删除**

---

## 7. 规则引擎 RuleEngine

### 7.1 文件类型

- 视频：`.mp4 .mkv .avi .ts .flv .rmvb .wmv .mov .m2ts .iso .m4v .mpg .mpeg`
- 图片：`.jpg .jpeg .png .webp .bmp .gif .tbn .avif`
- 音频：`.mp3 .flac .wav .m4a .aac .ogg .ape .wma .opus .dts .ac3`
- 字幕：`.srt .ass .ssa .vtt .sub .idx .sup`

### 7.2 关键词匹配

- 内置约 80 条广告词
- 从 `keywords.txt` 追加
- 纯英文短词（≤3 字符）做单词边界匹配，避免 1024P 误判
- 中文按子串匹配
- 域名正则额外识别常见广告站
- 裸域名识别：非视频文件名中的常见域名（com / net / vip / cc / top 等）按广告处理；视频文件不套用，避免误判正常影片名

### 7.3 单文件判定 `EvaluateFile`

优先级从高到低：

1. 字幕、音频、NFO、刮削图 → 保护
2. 视频：
   - `size >= mainVideoMinMb` → 正片，保护
   - `size > maxPromoVideoSizeMb` → 保护
   - 文件名命中广告词 → 宣传视频
   - 主视频旁的小视频 → 宣传视频
   - 否则保护
3. 图片：
   - 内容图/刮削图/单图 ≥ 保护体积/图集 → 保护
   - 文件名命中广告词 → 广告图片
   - 主视频旁的小图 → 广告图片
4. 其他扩展名：
   - 命中待清理扩展名 → 广告文件
   - 文件名命中广告词 → 广告文件

### 7.4 目录判定

按顺序：

1. **手动保护** → 永不进入队列；其父目录也不能整夹删除
2. **手动广告** → 类型「手动标记」；若含正片/图集/保护内容则标 `skipped`
3. **小文件目录**（`deleteAllSmallFolders`）
   - 整棵子树每个文件 `< allSmallFolderMaxMb`
   - 文件数 `>= allSmallFolderMinFiles`
   - 目录必须已扫描、未截断、所有子目录内容已知
   - 类型「小文件目录」
4. **保护目录名** → 跳过（V/P/T/照片/图片/视频/相册/图集、Season、CD1 等）
5. **含正片/图集/保护内容** → 跳过
6. **推广子目录**：目录名命中 `｜...｜`、`__`、海天/禁片天堂等 → 类型「推广子目录」
7. **碎文件目录**：整棵子树全是广告文件、文件数 ≥ `scatterMinFileCount` → 类型「碎文件目录」
8. **假套壳目录**：小视频数 ≤ `fakeShellMaxSmallVideos`、图片 ≤3、有广告证据 → 类型「假套壳目录」
9. **空目录**：已扫描、无直接子项、未截断 → 类型「空目录」

父目录整夹删除优先：子项若在已选父目录下，自动跳过。

### 7.5 小文件目录算法

```text
ComputeAllSmall(dir):
    if dir 未扫描 or dir.truncated: return false
    if 子树文件数 < allSmallFolderMinFiles: return false
    for each child in directChildren:
        if child is dir:
            if child 未知 or not child.AllSmall: return false
        else:
            if child.size >= allSmallFolderMaxMb: return false
    return true
```

> 这条规则不看广告特征，会删除正常短视频合集和图片文件夹，默认开启是产品选择，必须在设置页明确提示风险。

### 7.6 文件名净化

只重命名，不删除。候选条件：

- 索引中的文件（不是目录）
- `size >= renameMinSizeMb`
- 不在 `pending` / `pending_review` 队列里
- 净化后名字不同，且不与同目录其他条目冲突

算法：

1. 分离扩展名
2. 移除裸域名（com / net / vip / cc 等）
3. 移除 `@`
4. 可选移除 `【纯英文推广码】`
5. 去掉开头的前缀符号和表情
6. 只有确实移除了广告内容才改名；仅多空格/结尾符号不改
7. 结果为空、过短、超过 240 字符或同名 → 跳过

改名成功后更新 `index.json` 并写 `journal.jsonl`（`op=RENAME`）。删除队列清空后自动执行，也可通过 API 手动预览/执行。

---

## 8. 队列生成 Reviewer

```text
items = snapshot.items
children = group by parent
stats = 递归统计每个目录：
    HasMainVideo
    HasPhotoSet
    HasProtectedContent
    HasAdEvidence
    AllJunk
    AllSmall
    Known
    FileCount / TotalSize

for each item:
    if 根路径: skip
    if 手动保护 or 是保护目录的父级: skip
    if 手动广告: 入队（手动标记）
    if 文件且命中广告: 入队
    if 目录:
        小文件目录 → 入队
        保护目录名 → skip
        含正片/图集/保护内容 → skip
        推广子目录 / 碎文件目录 / 假套壳 / 空目录 → 入队

父目录优先去重
未知内容的推广目录：在线列一次，确认无正片后才 pending，否则 skipped
queue.ReplacePending(result)
```

`ReplacePending` 只替换 `pending` / `pending_review` / `skipped`，保留 `done` / `failed` 历史。

---

## 9. 删除 BatchDeleter

### 9.1 单批流程

```text
取同一父目录下最多 batchSize 项
POST /api/fs/remove { dir, names }
成功后：
    标记 done
    目录项驱逐整个子树索引
    子项标记 done（随父目录删除）
    记录 journal
    更新小时/日/本次计数
    sleep pauseSeconds + random(0..jitterSeconds)
失败：
    attempts++
    nextAt = now + min(3600, 30 * 2^attempts)
    超过 maxAttempts → failed
```

### 9.2 风控与异步锁

| 情况 | 行为 |
|---|---|
| HTTP 429 | 30 分钟冷却 |
| HTTP 403/405/451 | 6 小时冷却 |
| 响应含 `blocked` / `访问已达上限` | 6 小时冷却 |
| 返回码 `990019` 或消息含 990019 | 视为异步锁：等待 45/90/135 秒重试同一批，连续失败才冷却 |

### 9.3 写请求超时（重要）

- 读请求超时：`requestTimeoutSeconds`（默认 35s）
- 写请求超时：至少 120s
- 超时后**不要盲目重试**：
  1. 等 15 秒
  2. 列一次父目录
  3. 名字都不在了 → 按成功处理
  4. 部分还在 → 已删的标 done，剩余的按失败退避
  5. 无法核对 → 全部按失败处理

`HttpClient.Timeout` 设为无限，由每个请求的 `CancellationTokenSource.CancelAfter` 控制。

---

## 10. 风控 Governor

持久化到 `state.json`：

- `paused`：手动暂停
- `cooldownUntil` / `cooldownReason` / `hardRisk`
- 日/小时计数按 key 自动重置
- 软冷却：5、10、15…最多 30 分钟，成功后重置连续命中
- 硬冷却：6 小时

`AvailableSlots(now)` 返回本次/小时/日/请求四个上限的最小剩余。

---

## 11. Web API

所有响应均为 JSON，UTF-8。

| 方法 | 路径 | 说明 |
|---|---|---|
| GET | `/api/health` | 健康检查 |
| GET | `/api/status` | 阶段、队列、计数、冷却、日志 |
| GET | `/api/queue?page=&pageSize=&status=` | 分页队列，返回 items/total/page/totalPages；不带 page 时兼容旧数组 |
| GET | `/api/logs?limit=` | 最近日志 |
| POST | `/api/pause` | 暂停 |
| POST | `/api/resume` | 继续 |
| POST | `/api/scan` | 立即扫描 |
| POST | `/api/review` | 用现有快照重算队列，不重扫 |
| POST | `/api/cooldown/clear` | 清除冷却并重新扫描 |
| POST | `/api/queue/retry` | failed 重置为 pending |
| GET | `/api/config` | 当前配置，密码返回 `******` |
| POST | `/api/config/test` | 测试登录，不保存 |
| POST | `/api/config` | 保存配置并热生效 |
| GET/POST | `/api/keywords` | 读取/保存关键词 |
| GET/POST | `/api/manual` | 读取/保存手动名单 |
| GET | `/api/fs/browse?path=` | 从快照浏览文件夹 |
| POST | `/api/queue/skip` | 忽略队列中的某一项 |
| GET/POST | `/api/extensions` | 扩展名三态规则与压缩包上限 |
| GET | `/api/rename/preview` | 预览可净化的文件名 |
| POST | `/api/rename` | 执行文件名净化（只改名不删除） |
| GET | `/api/system/info` | 端口、UID、时区、版本、重启开关 |
| POST | `/api/system/restart` | 进程自重启（需登录） |
| POST | `/api/auth/login` | 登录，写 HttpOnly Cookie |
| POST | `/api/auth/logout` | 退出登录 |
| GET | `/api/auth/me` | 当前用户与鉴权状态 |
| POST | `/api/auth/password` | 修改密码，旧会话立即失效 |

### 11.1 `POST /api/config` 请求体（扁平）

```json
{
  "url": "http://host:port",
  "username": "admin",
  "password": "",
  "rootPaths": ["/115网盘/国产"],
  "scanDepth": 3,
  "scanDelayMs": 1000,
  "scanIntervalHours": 24,
  "deleteEnabled": false,
  "batchSize": 5,
  "pauseSeconds": 15,
  "jitterSeconds": 5,
  "maxItemsPerRun": 30,
  "maxItemsPerHour": 60,
  "maxItemsPerDay": 200,
  "maxRequestsPerHour": 80,
  "activeHours": ["02:00-06:00"],
  "mainVideoMinMb": 100,
  "maxPromoVideoSizeMb": 55,
  "singleImageProtectMb": 2,
  "photoSetMinCount": 5,
  "photoSetMinTotalMb": 20,
  "fakeShellMaxSmallVideos": 1,
  "scatterMinFileCount": 5,
  "scatterMaxFileSizeMb": 55,
  "scatterAggressive": false,
  "protectPhotoSets": true,
  "cleanScatterFolders": true,
  "snapshotMinAgeMinutes": 10,
  "deleteAllSmallFolders": true,
  "allSmallFolderMaxMb": 50,
  "allSmallFolderMinFiles": 1
}
```

规则：

- `null` 字段表示不修改
- `password` 为空或 `******` 表示沿用原密码
- 连接/路径/扫描参数变化 → 请求重新扫描
- 仅安全阈值变化 → 请求重算队列，不重扫
- 仅删除策略变化 → 只保存，不打断当前删除

### 11.2 `POST /api/keywords`

```json
{ "keywords": ["关键词1", "关键词2"] }
```

去重、去空、单条 ≤100 字符、最多 5000 条；写入 `keywords.txt`，调用 `RuleEngine.Reload()` 并请求重算队列。

### 11.3 `POST /api/manual`

```json
{
  "adFolders": ["/115网盘/国产/xxx"],
  "protectedFolders": ["/115网盘/国产/yyy"]
}
```

路径必须位于根路径下；保存到 `manual.json` 并请求重算队列。

### 11.4 `GET /api/fs/browse`

返回：

```json
{
  "ok": true,
  "path": "/115网盘/国产",
  "parent": null,
  "roots": ["/115网盘/国产"],
  "isRoot": true,
  "exists": true,
  "truncated": false,
  "ad": false,
  "protectedFolder": false,
  "children": [
    { "name": "子目录", "path": "/115网盘/国产/子目录", "truncated": false }
  ]
}
```

只读 `index.json`，不访问网盘。

---

## 12. Web 控制台

单文件 `wwwroot/index.html`，无前端构建。设计目标：专业运维控制台，而不是模板化后台。

### 12.1 布局

```text
┌────┬──────────────────────────────────────────────┐
│左栏│ 顶栏：标题 / 地址 / 阶段 / 时钟 / 设置        │
│图标│ 概览：阶段大面板 + 右侧三张统计卡             │
│    │ 命令条：扫描 / 重算 / 暂停 / 继续 / 冷却 / 重试│
│    │ 删除队列：筛选、条数、展开、状态表            │
│    │ 运行日志：分色、跟随最新                      │
└────┴──────────────────────────────────────────────┘
```

设计要点：

- 深墨蓝底色 `#080d14`，琥珀色主色 `#e6b567`，青色成功 `#4bd0b0`，红色危险 `#f0776d`
- 数字用等宽字体 + `tabular-nums`
- 只有概览面板使用大字号，其他保持克制
- 卡片圆角分级：大面板 18px，统计卡 14px，面板 16px
- 不做满屏同构卡片

### 12.2 设置弹窗

- 固定高度 `min(760px, 100vh - 56px)`，切换标签不改变大小
- 左侧竖向标签：连接 / 扫描 / 识别阈值 / 删除策略 / 关键词与名单 / 扩展名 / 安全
- 只有内容区滚动，底部按钮固定
- 保存成功用右下角 Toast，不再用浏览器 `alert`
- 开启删除时用自定义确认框二次确认

### 12.3 队列面板

- 默认折叠，展开后默认 20 条
- 状态筛选：全部 / 待删 / 待复核 / 失败 / 跳过 / 已删
- 列：状态、类型、路径、原因、尝试、操作
- 每行「忽略」调用 `/api/queue/skip`

### 12.4 目录选择

- 从快照浏览，不访问网盘
- 面包屑、上一级、子目录筛选
- 标记为广告 / 标记为保护 / 取消标记
- 标记结果写回设置页文本框，点「保存关键词与名单」才持久化

### 12.5 前端函数约定

页面内使用原生 JS，轮询：

- `/api/status` 每 3 秒
- `/api/queue` 每 8 秒（仅展开时）

所有用户可见消息用 Toast，破坏性操作用确认框。

---

## 13. Docker 构建与部署

### 13.1 Dockerfile

```dockerfile
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY src/OpenList.Core/OpenList.Core.csproj src/OpenList.Core/
COPY src/OpenList.Web/OpenList.Web.csproj src/OpenList.Web/
RUN dotnet restore src/OpenList.Web/OpenList.Web.csproj
COPY src/ src/
RUN dotnet publish src/OpenList.Web/OpenList.Web.csproj -c Release -o /app /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:8.0
WORKDIR /app
COPY --from=build /app .
COPY docker/entrypoint.sh /app/entrypoint.sh
COPY data/config.example.json data/keywords.txt data/extensions.txt /app/defaults/
ENV ASPNETCORE_URLS=http://+:12882 \
    OPENLIST_DATA=/data \
    OPENLIST_CONFIG=/data/config.json \
    TZ=Asia/Shanghai
RUN chmod +x /app/entrypoint.sh && mkdir -p /data && chown -R app:app /app /data
USER app
VOLUME ["/data"]
EXPOSE 12882
HEALTHCHECK --interval=30s --timeout=5s --start-period=20s --retries=3 \
    CMD bash -c 'exec 3<>/dev/tcp/127.0.0.1/12882' || exit 1
ENTRYPOINT ["/app/entrypoint.sh"]
```

`entrypoint.sh` 在首次启动时把 `/app/defaults/config.example.json` 复制为
`/data/config.json`，并补齐 `keywords.txt`、`extensions.txt`，让空数据卷也能直接启动。

### 13.2 `.dockerignore`

```text
**/bin/
**/obj/
dist/
data/*
!data/config.example.json
!data/keywords.txt
!data/extensions.txt
tests/
.git/
```

### 13.3 compose

默认 `docker-compose.yml` 直接拉取 GHCR 镜像：

```yaml
services:
  openlist-cleaner:
    image: ghcr.io/<owner>/<repo>:latest
    container_name: openlist-cleaner
    restart: always
    ports:
      - "12882:12882"
    volumes:
      - ./data:/data
    user: "0:0"
```

首次启动由 entrypoint 自动生成 `/data/config.json`、`keywords.txt`、`extensions.txt`，空数据卷也能直接启动。

本地构建用 `docker-compose.build.yml`：

```bash
docker compose -f docker-compose.build.yml up -d --build
```

### 13.4 构建（Windows + WSL 示例）

```bash
wsl -d Ubuntu
cd /mnt/e/plan/Openlist/Openlist/OpenList-Docker
docker build -t openlist-adult-cleaner:latest -f docker/Dockerfile .
docker compose up -d
```

多架构：

```bash
docker buildx build --platform linux/amd64,linux/arm64 \
  -t yourname/openlist-adult-cleaner:latest --push .
```

### 13.5 GitHub Actions 与 GHCR

仓库自带 `.github/workflows/docker-build.yml`：

- push 到 `main`、推送 `v*` 标签或手动触发时运行
- 构建 `linux/amd64` 与 `linux/arm64`
- 推送到 `ghcr.io/<owner>/<repo>:latest`、标签和短 SHA
- 使用 GitHub Actions 缓存加速

GHCR 拉取版就是默认的 `docker-compose.yml`，本地构建用 `docker-compose.build.yml`：

```bash
docker compose up -d
# 或
docker compose -f docker-compose.build.yml up -d --build
```

首次推送后，如果包不是公开的，需要在 GitHub Packages 设置里改成 public，或先 `docker login ghcr.io`。

---

## 14. 验收测试清单

### 14.1 安全与状态

- [ ] 首次启动只扫描，不删除
- [ ] `delete.enabled=false` 时队列只增不删
- [ ] 关闭删除开关后，当前批次结束即停止
- [ ] 快照不足 `snapshotMinAgeMinutes` 不删除
- [ ] 冷却重启后仍生效
- [ ] 队列重启后不丢、不重复删
- [ ] 手动保护目录及其父目录都不被整夹删除
- [ ] 手动广告目录若含正片/图集 → `skipped`

### 14.2 删除节奏

- [ ] 每批不超过 `batchSize`
- [ ] 批间等待 ≥ `pauseSeconds` + 抖动
- [ ] 达到日/时/本次上限后停止
- [ ] 429/405/`990019` 正确冷却或重试
- [ ] 写请求超时后核对目录，不重复删

### 14.3 规则

- [ ] ≥100MB 视频永不因广告词删除
- [ ] 图集目录不整夹删除（除非开启小文件规则）
- [ ] 推广目录在线确认后入队
- [ ] 小文件目录：整棵子树所有文件 < 阈值才入队
- [ ] 深度截断/内容未知的目录不触发小文件规则
- [ ] 空目录入队

### 14.4 界面

- [ ] 设置 5 个标签切换时弹窗高度不变
- [ ] 测试连接成功/失败提示正确
- [ ] 保存阈值后只重算队列，不重扫
- [ ] 关键词保存后立即生效
- [ ] 手动名单保存后队列更新
- [ ] 目录浏览器可进入子目录、筛选、标记
- [ ] 队列筛选、展开、忽略正常
- [ ] 日志分色、跟随最新
- [ ] 移动端单列布局

---

## 15. 实现顺序建议

1. **M1 骨架**：项目、配置、日志、JSON 读写、扫描、只读队列
2. **M2 删除**：BatchDeleter、批间等待、上限、冷却、断点恢复
3. **M3 Docker**：Dockerfile、compose、数据卷、健康检查
4. **M4 控制台**：状态、队列、暂停/继续、立即扫描
5. **M5 规则增强**：关键词编辑、手动名单、阈值、小文件目录
6. **M6 打磨**：超时核对、990019 重试、UI 重构、验收

---

## 16. 已知坑与约束

1. `AppConfig.CopyFrom` 必须原地更新，不能替换子对象。
2. `RuleEngine` 启动时缓存关键词/扩展名，需要 `Reload()`。
3. 删除循环必须检查 `delete.enabled`，否则关开关后还会继续删。
4. 写请求超时不能盲目重试，必须先核对目录。
5. `HttpClient.Timeout` 要设为无限，按请求用 CTS 控制超时。
6. 前端静态文件会进镜像，改页面后必须重新构建镜像。
7. 浏览器会缓存 `index.html`，调试时用强制刷新。
8. Docker 环境在 Windows 上通常装在 WSL 里，Windows 侧没有 `docker` 命令。
9. 通过 PowerShell 向 WSL 传中文路径容易乱码，测试脚本里优先用根路径动态拼接或用 Unicode 转义。
10. `journal.jsonl` 和 `state.json` 是审计/恢复依据，不要手动清空。

---

## 17. 当前部署差异（截至本文）

代码默认值是安全只读模式；当前实际部署被调成了：

```json
{
  "delete": {
    "enabled": true,
    "batchSize": 5,
    "pauseSeconds": 30,
    "jitterSeconds": 10,
    "activeHours": [],
    "maxItemsPerRun": 100000,
    "maxItemsPerHour": 100000,
    "maxItemsPerDay": 1000000,
    "maxRequestsPerHour": 100000
  },
  "safety": {
    "deleteAllSmallFolders": true,
    "allSmallFolderMaxMb": 50,
    "allSmallFolderMinFiles": 1
  }
}
```

交给新智能体时，建议先按代码默认值实现，再根据实际网盘调整；不要一上来就开启删除。

---

## 18. 登录鉴权与反向代理

### 18.1 账号

- 单管理员，默认 `admin / admin`
- 首次启动生成 `data/auth.json`，PBKDF2-SHA256（210,000 次迭代），不存明文
- `OPENLIST_ADMIN_PASSWORD` 只在 `auth.json` 不存在时使用
- 改密码会更新安全指纹，旧 Cookie 立即失效
- 忘记密码：删除 `data/auth.json` 重启，恢复默认 `admin / admin`

### 18.2 Cookie 与保护范围

- Cookie `olc_auth`：HttpOnly、SameSite=Strict、7 天滑动
- Secure 由 `X-Forwarded-Proto` 决定
- DataProtection 密钥持久化到 `data/keys/`，容器重启登录态不丢
- 公开路径：`/login.html`、`/api/auth/login`、`/api/auth/me`、`/api/health`
- 其他页面跳登录页，API 返回 401 JSON
- 登录失败 5 次锁定 5 分钟

### 18.3 反向代理

Nginx / Caddy 示例见 README，要点：

- 容器默认监听 `0.0.0.0:12882`；只想给反代访问时把 ports 改成 `127.0.0.1:12882:12882`
- 反代传递 `Host`、`X-Forwarded-For`、`X-Forwarded-Proto`
- HTTPS 在反代层终止

### 18.4 非 root 运行

- 镜像以 `app`（UID 1654）运行
- 想用非 root：先 `chown -R 1654:1654 data`，再把 compose 的 `user` 改成 `"1654:1654"`
- 宿主机 `data/` 必须对运行 UID 可写

### 18.5 重启与重建

- 面板设置全部热生效，保存响应统一带 `applied=hot`、`restartRequired=false`
- `POST /api/system/restart` 先返回，再调用 `StopApplication()`，依赖 compose `restart: always` 拉起
- 由 `OPENLIST_ALLOW_RESTART` 控制，默认允许
- 端口、TZ、`user`、`OPENLIST_AUTH_ENABLED`、镜像更新属于容器级修改，必须重建：

```bash
docker compose up -d --force-recreate
```

- 前端在重启时显示遮罩并轮询 `/api/health`，恢复后自动刷新

---

## 19. License

本项目使用 GNU Affero General Public License v3.0（AGPL-3.0），完整文本见 `LICENSE`。
通过网络提供服务时，需要按 AGPL-3.0 公开对应源代码。
