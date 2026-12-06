# OpenList Adult Cleaner — Docker/NAS 慢速删除版

![Build](https://github.com/aland685/openlist-slow-cleaner/actions/workflows/docker-build.yml/badge.svg)

按 `DOCKER_MODE_BLUEPRINT.md` 实现的可常驻 Docker 服务：**先快照、再生成队列、最后低频慢速删除**。  
默认 `delete.enabled=false`，第一次启动只会扫描和建队列，不会删除任何文件。

- 运行平台：Docker / NAS，支持 `linux/amd64` 与 `linux/arm64`
- 预构建镜像：`ghcr.io/aland685/openlist-slow-cleaner:latest`
- 常驻方式：`restart: always`
- 状态面板：`http://<主机IP>:12882`，默认监听 `0.0.0.0`，已启用登录鉴权
- 登录鉴权：默认开启，默认账号 `admin / admin`
- 持久化目录：`./data`（首次启动自动生成配置模板、关键词、扩展名）

---

## 0. 安装（Docker Compose）

### 0.1 前置条件

- Docker Engine 24+（含 Buildx）
- Docker Compose v2（`docker compose version` 可用）

Debian / Ubuntu 安装示例：

```bash
curl -fsSL https://get.docker.com | sh
sudo usermod -aG docker "$USER"
# 重新登录后生效
```

### 0.2 获取项目

```bash
git clone https://github.com/aland685/openlist-slow-cleaner.git
cd openlist-slow-cleaner
```

`data` 目录可以留空。首次启动会自动把镜像里的配置范本复制成 `data/config.json`，并生成默认的 `keywords.txt`、`extensions.txt`。

### 0.3 启动

`docker-compose.yml` 就是下面这样，直接执行 `docker compose up -d` 即可：

```yaml
services:
  openlist-cleaner:
    image: ghcr.io/aland685/openlist-slow-cleaner:latest
    container_name: openlist-cleaner
    restart: always
    ports:
      - "12882:12882"
    volumes:
      - ./data:/data
    user: "0:0"
```

```bash
docker compose up -d
```

会自动拉取 GitHub Actions 构建好的多架构镜像，不需要手动构建、也不需要提前准备配置文件。

如果你更想先编辑配置再启动，也可以手动复制范本：

```bash
cp data/config.example.json data/config.json
# 编辑 data/config.json 后
docker compose up -d
```

想从源码本地构建：

```bash
docker compose -f docker-compose.build.yml up -d --build
```

### 0.4 首次访问

```text
http://<主机IP>:12882
默认账号：admin / admin
```

登录后立刻在「设置 → 安全」修改密码，再在「连接」里填 OpenList 地址、账号、密码、根路径。

> 面板里的所有设置都会写入 `./data/config.json`，重启容器、升级镜像都不会丢失；请不要删除 `data` 目录。
> 不要在 compose 里设置 `OPENLIST_URL`、`OPENLIST_ROOT_PATHS` 等连接变量，否则会覆盖面板保存的配置。

### 0.5 数据目录权限

默认以 root 运行，兼容 NAS 常见的挂载目录。想改成非 root：

```bash
sudo chown -R 1654:1654 data
# 编辑 docker-compose.yml，把 user: "0:0" 改成 user: "1654:1654"
docker compose up -d
```

### 0.6 更新

```bash
# 使用 GHCR 镜像
docker compose pull
docker compose up -d

# 从源码本地构建
git pull
docker compose -f docker-compose.build.yml up -d --build
```

> GitHub Actions 会在 push 到 `main`、推送 `v*` 标签或手动触发时，自动构建并推送
> `linux/amd64` 与 `linux/arm64` 镜像到 GHCR。主 `docker-compose.yml` 使用的就是该镜像。

---

## 1. 快速开始

```bash
# 1. 启动（自动拉取 GHCR 镜像，首次启动自动生成配置模板）
docker compose up -d

# 本地构建版本：
# docker compose -f docker-compose.build.yml up -d --build

# 2. 打开面板
# http://<主机IP>:12882

# 首次登录：
#   - 默认账号 admin，密码 admin
#   - 登录后请在「设置 → 安全」里修改密码
#   - 也可以用 OPENLIST_ADMIN_PASSWORD 覆盖初始密码

# 3. 点右上角「设置」，按标签页填写：
#    连接：OpenList 地址、用户名、密码、根路径
#    扫描：深度 / 每目录延迟 / 扫描间隔
#    识别阈值：广告视频体积、正片体积、图集保护、假套壳、碎文件目录等
#    删除策略：开关、批大小、批间暂停、抖动、上限、执行时段
#    关键词与名单：广告关键词、手动广告目录、保护目录
#    扩展名：删除/不处理/保护三态、压缩包体积上限
#    安全：修改密码、退出登录、重启服务
#    点「测试连接」确认能登录，再「保存并应用」
```

保存后会写回 `data/config.json` 并立即生效，不需要重启容器。
改识别阈值或关键词后只重算队列，不会重新扫盘。
首次运行只会扫描并生成队列，`delete.enabled=false` 时不会删除任何文件。

首次启动流程：

```text
SNAPSHOT（只读扫描） -> REVIEW（生成 queue.json） -> IDLE
```

确认队列没有误判后，把 `data/config.json` 里的：

```json
"delete": { "enabled": true }
```

改为 `true`，然后：

```bash
docker compose restart openlist-cleaner
```

> 首次扫描后至少等待 `safety.snapshotMinAgeMinutes`（默认 10 分钟）才允许删除，
> 这是为了满足“没有快照 / 首次扫描不允许直接删除”的安全要求。

### 使用环境变量配置（可选，会覆盖面板设置）

> 注意：这些环境变量优先级高于 `config.json`。如果设置了，网页面板里保存的
> 地址/账号/密码/根路径在重启后会被环境变量覆盖。推荐直接用面板「设置」。

```yaml
environment:
  - TZ=Asia/Shanghai
  - OPENLIST_URL=http://192.168.0.30:33441
  - OPENLIST_USERNAME=admin888
  - OPENLIST_PASSWORD=your-password
  - OPENLIST_ROOT_PATHS=/115网盘/国产
  - OPENLIST_DELETE_ENABLED=false
  - OPENLIST_ACTIVE_HOURS=02:00-06:00
  - OPENLIST_MAX_ITEMS_PER_DAY=200
  - OPENLIST_BATCH_SIZE=5
```

环境变量会覆盖 `config.json` 中的同名字段。

### 1.1 登录与反向代理

鉴权默认开启。相关环境变量：

| 变量 | 默认 | 说明 |
|---|---|---|
| `OPENLIST_AUTH_ENABLED` | `true` | 设为 `false` 关闭登录（只建议内网调试） |
| `OPENLIST_ADMIN_USER` | `admin` | 初始用户名 |
| `OPENLIST_ADMIN_PASSWORD` | `admin` | 初始密码；已有 `data/auth.json` 时忽略 |
| `OPENLIST_ALLOW_RESTART` | `true` | 是否允许面板「重启服务」 |

密码重置：删除 `data/auth.json` 后重启容器，会重新生成初始密码（或读取 `OPENLIST_ADMIN_PASSWORD`）。

Nginx 示例：

```nginx
server {
    listen 443 ssl;
    server_name cleaner.example.com;

    location / {
        proxy_pass http://127.0.0.1:12882;
        proxy_set_header Host $host;
        proxy_set_header X-Real-IP $remote_addr;
        proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
        proxy_set_header X-Forwarded-Proto $scheme;
    }
}
```

Caddy 示例：

```caddy
cleaner.example.com {
    reverse_proxy 127.0.0.1:12882
}
```

说明：

- 默认监听 `0.0.0.0:12882`，方便局域网直接访问；已启用登录鉴权，仍建议配合防火墙。
- 如果只通过反向代理访问，把 compose 的 `ports` 改成 `127.0.0.1:12882:12882`，然后 `proxy_pass http://127.0.0.1:12882`。
- 反代终止 HTTPS 后，`X-Forwarded-Proto` 会让登录 Cookie 自动带 `Secure`。
- 可选在反代层再叠加 Basic Auth，形成双层保护。
- 默认以 root 运行；想用非 root，先 `chown -R 1654:1654 data`，再把 compose 的 `user` 改成 `"1654:1654"`。

### 1.2 扩展名规则与重启

`data/extensions.txt` 支持三态：

```text
# 格式: 扩展名|1 删除 / 0 不处理 / 2 保护|说明
.apk|1|安卓安装包
.pdf|2|文档资料，永不删除
```

- 删除：命中扩展名就进队列
- 不处理：保留在列表但不删
- 保护：任何情况下都不删，包括文件名命中广告词
- 面板「设置 → 扩展名」可以新增、修改状态、删除，保存后立即重载并重算队列

压缩包（`.zip/.rar/.7z/.tar/.gz/.bz2/.xz`）默认只删除 100MB 以内的；超过上限且文件名不含广告词的压缩包会保留。上限可在同一页修改，`0` 表示不限制。

重启说明：

- 面板里的设置全部即时生效，不需要重启
- 端口映射、`TZ`、`user`、`OPENLIST_AUTH_ENABLED` 和镜像更新需要重建容器
- 「设置 → 安全」里有「重启服务」按钮，用于进程级重启；环境变量类修改仍需执行：

```bash
docker compose up -d --force-recreate
```

---

### 1.3 文件名净化

只对大于指定体积的文件重命名，不删除文件：

- 移除文件名里的广告域名（`489155.com`、`fuu92.com` 等）
- 移除 `@` 和开头的前缀符号/表情
- 可选移除 `【ev168888】` 这类纯英文推广码
- 保留扩展名和正常中文标题
- 只处理 ≥ 阈值的文件（默认 100MB）
- 删除队列清空后自动执行；也可以在「设置 → 识别阈值 → 文件名净化」里预览、立即执行
- 改名会写入 `journal.jsonl`，不会动小文件和正在排队删除的文件

API：`GET /api/rename/preview`、`POST /api/rename`

---

## 2. 目录结构

```text
OpenList-Docker/
├── src/
│   ├── OpenList.Core/          # API、规则、索引、队列、调度、风控、日志
│   ├── OpenList.Web/           # ASP.NET Core Minimal API + 状态面板
│   └── OpenList.Worker/        # 无 Web 的纯控制台版本（可选）
├── docker/
│   ├── Dockerfile
│   ├── Dockerfile.prebuilt    # 可选：使用本地 publish 产物构建
│   └── entrypoint.sh           # 首次启动复制配置模板到 /data
├── docker-compose.yml          # 默认：直接拉取 GHCR 镜像
├── docker-compose.build.yml    # 可选：本地源码构建
├── data/
│   ├── config.json             # 运行配置（密码明文，注意权限）
│   ├── config.example.json
│   ├── keywords.txt            # 广告关键词
│   ├── extensions.txt          # 扩展名规则（删除 / 不处理 / 保护）
│   ├── index.json              # 扫描快照（运行时生成/更新）
│   ├── queue.json              # 待删队列
│   ├── state.json              # 冷却、日/小时计数、暂停状态
│   ├── journal.jsonl           # 审计日志
│   ├── manual.json             # 手动广告/保护名单
│   └── logs/openlist.log       # 运行日志
└── README.md
```

---

## 3. 删除节奏

`data/config.json` 的 `delete` 段：

| 字段 | 默认 | 说明 |
|---|---:|---|
| `enabled` | `false` | 总删除开关，默认只读 |
| `batchSize` | `5` | 每个 `fs/remove` 请求最多删几项（同一父目录） |
| `pauseSeconds` | `15` | 批次之间最少等待 |
| `jitterSeconds` | `5` | 在等待上叠加 `0~5s` 随机抖动 |
| `maxItemsPerRun` | `30` | 一次进程生命周期内最多删多少项 |
| `maxItemsPerHour` | `60` | 跨周期每小时上限 |
| `maxItemsPerDay` | `200` | 跨周期每天上限 |
| `activeHours` | `02:00-06:00` | 只在该时段执行；空数组表示全天 |
| `maxRequestsPerHour` | `80` | 每小时写请求上限 |

执行逻辑：

```text
while pending:
    if 不在时段 / 暂停 / 冷却中 / 达到上限: 等待
    取同一父目录下最多 batchSize 项
    POST /api/fs/remove
    写 journal、更新 queue、驱逐 index
    sleep pauseSeconds + random(0..jitterSeconds)
```

文件夹算 **1 项**，由网盘一次性删除；删除父目录后，队列中的子项会自动标记为
`done (随父目录删除)`，不会重复发请求。

---

## 4. 安全规则

- 没有快照不删除；首次扫描不立即删除。
- `>=100MB` 视频视为正片，绝不因为文件名命中广告词而删除。
- 图集保护：同目录 `>=5` 张非刮削图片且总量 `>=20MB` 时，不整夹删除。
- 单张 `>=2MB` 图片、与主视频/文件夹同名的预览图保护。
- 字幕、NFO、海报、音轨、预告/花絮默认保护。
- `V` / `P` / `T` / `照片` / `图片` / `视频` / `相册` / `图集` 目录不整夹删除。
- 虚假样片目录：小视频数量 `<=1` 且存在广告特征才考虑整夹删除。
- 裸域名识别：非视频文件名中出现常见域名（`.com`、`.vip`、`.cc` 等）时按广告处理；视频文件不套用这条规则，避免误伤正常影片名。
- 小文件目录：整棵子树所有文件都小于 `allSmallFolderMaxMb`（默认 50MB）时，整夹删除；不看广告关键词，也不保留图集/目录名豁免。
- 推广目录：整夹删除前若快照没有内容记录，会在线列一次目录，确认无正片后才进入 `pending`。
- 冷却持久化：`state.json` 重启后仍生效。
- 所有请求串行，最小间隔由 `openlist.minRequestIntervalMs` 控制。

遇到以下情况立即停止并冷却：

| 情况 | 冷却 |
|---|---|
| API `990019` | 5~30 分钟软冷却，连续命中逐步升级 |
| HTTP 429 / 明确限流 | 30 分钟 |
| HTTP 405/403/451、`blocked`、`访问已达上限` | 6 小时 |
| 网络超时 | 不算风控，只做短退避重试 |

---

## 5. 面板与 API

面板：`GET /`

| 接口 | 说明 |
|---|---|
| `GET /api/health` | 健康检查 |
| `GET /api/status` | 阶段、队列、今日/小时计数、冷却、日志 |
| `GET /api/queue?page=1&pageSize=20&status=pending` | 分页队列，返回 `items/total/page/totalPages`；不带 `page` 时兼容旧的数组返回 |
| `POST /api/pause` | 暂停 |
| `POST /api/resume` | 继续 |
| `POST /api/scan` | 立即扫描（扫描/复核完成后才继续删除） |
| `POST /api/cooldown/clear` | 清除冷却并重新扫描 |
| `POST /api/queue/retry` | 把 failed 项重置为 pending |
| `GET /api/config` | 当前配置（密码打码） |
| `POST /api/config/test` | 用表单参数测试 OpenList 登录 |
| `POST /api/config` | 保存配置并热生效（写回 config.json、重新登录、按需重扫） |
| `GET /api/keywords` / `POST /api/keywords` | 读取/保存广告关键词（保存后立即重载并重算队列） |
| `GET /api/manual` / `POST /api/manual` | 手动广告名单 / 保护目录 |
| `GET /api/fs/browse?path=` | 从现有快照浏览文件夹（不访问网盘） |
| `POST /api/review` | 用现有快照重算队列，不重新扫盘 |
| `POST /api/queue/skip` | 把队列中某一项标记为忽略 |
| `GET/POST /api/extensions` | 读取/保存扩展名规则与压缩包体积上限 |
| `GET /api/system/info` | 端口、UID、时区、版本、重启开关 |
| `POST /api/system/restart` | 重启服务（需登录） |
| `POST /api/auth/login` | 登录，写 HttpOnly Cookie |
| `POST /api/auth/logout` | 退出登录 |
| `GET /api/auth/me` | 当前用户与鉴权状态 |
| `POST /api/auth/password` | 修改密码（旧会话立即失效） |
| `GET /api/logs?limit=100` | 最近日志 |

---

## 6. 数据文件与断点恢复

- `index.json`：扫描快照。进程重启后保留。
- `queue.json`：`pending / pending_review / done / failed / skipped`。
- `state.json`：冷却、暂停、日/小时计数。
- `journal.jsonl`：每行一条删除审计，8MB 自动轮转。
- `manual.json`：手动标记为广告 / 保护的目录，保存后立即重算队列。
- `logs/openlist.log`：运行日志，8MB 自动轮转。

进程重启后：

- 队列不丢；
- 已完成项不会重复删；
- 未完成项按 `nextAt` 和退避继续；
- 冷却仍然生效，不会立即重试。

---

## 7. 构建多架构镜像

x86_64 NAS 本机直接：

```bash
docker build -t openlist-adult-cleaner:latest .
```

ARM64 / 同时构建两种架构：

```bash
docker buildx create --use --name openlist-builder

docker buildx build \
  --platform linux/amd64,linux/arm64 \
  -t yourname/openlist-adult-cleaner:latest \
  --push .
```

Dockerfile 使用 `mcr.microsoft.com/dotnet/sdk:8.0` 和
`mcr.microsoft.com/dotnet/aspnet:8.0`，两者均为多架构镜像。

### 7.1 离线/预构建方式

本机已构建的 amd64 镜像已导出到：

```text
dist/openlist-adult-cleaner-linux-amd64.tar
dist/SHA256SUMS.txt
```

复制到 NAS 后直接加载：

```bash
docker load -i openlist-adult-cleaner-linux-amd64.tar
docker run -d --name openlist-cleaner --restart always \
  -p 12882:12882 -v /path/to/data:/data \
  openlist-adult-cleaner:latest
```

网络无法访问 MCR 时，也可以先发布再只拉取较小的 aspnet 运行时镜像：

```bash
dotnet publish src/OpenList.Web/OpenList.Web.csproj -c Release -o publish
docker build -f docker/Dockerfile.prebuilt publish -t openlist-adult-cleaner:latest .
```

`Dockerfile.prebuilt` 只负责把已发布文件放进运行时镜像，不包含 SDK。

---

## 8. 可选：纯 Worker 版本

不需要 Web 面板时：

```bash
dotnet run --project src/OpenList.Worker/OpenList.Worker.csproj
```

它与 Web 版本共用同一套 Core 规则和数据文件。**不要同时运行两个实例扫同一个网盘。**

---

## 9. 真机上线建议

1. 先保持 `delete.enabled=false` 跑 24 小时，只看日志和面板队列。
2. 检查 `queue.json` 中是否有误判；必要时调整 `keywords.txt`、`extensions.txt`、`safety`。
3. 选一个小目录，把 `batchSize` 调到 `3`、`pauseSeconds` 调到 `30`，开启删除观察。
4. 稳定后再恢复 `batchSize=5` 并扩大根路径。
5. 不要与 Windows 版同时扫描同一个网盘。

---

## 10. 验收对照

- [x] 首次运行只建快照，不删除
- [x] 每批不超过 `batchSize`
- [x] 批间等待不小于 `pauseSeconds`（另加随机抖动）
- [x] 达到 `maxItemsPerDay` 自动停止到次日
- [x] 429/405/990019 进入冷却，重启仍生效
- [x] 进程重启后队列不丢、不重复删
- [x] 图集、短视频合集、V/P/T 不被整夹删除
- [x] amd64 / arm64 同一 Dockerfile
- [x] 日志包含批次、路径、结果、耗时

---

## 11. 本地 Mock 验证

仓库自带一个极简 OpenList Mock，可以在不接触真实网盘的情况下验证扫描、队列、删除、冷却：

```bash
# 1. 启动 Mock（默认 127.0.0.1:18090）
python3 tests/mock_openlist.py

# 2. 准备测试配置：把 data/config.json 的 url 改为 http://127.0.0.1:18090
#    openlist.username/password 填任意非空值
#    openlist.rootPaths 改为 ["/115网盘/国产"]
#    delete.enabled=false，activeHours=[]，snapshotMinAgeMinutes=0

# 3. 启动容器（Linux 下用 host 网络方便访问 Mock）
docker run -d --name openlist-test --network host \
  -v "$PWD/data:/data" openlist-adult-cleaner:latest

# 4. 看队列：应包含广告文件、推广子目录、假套壳目录、空目录，
#    且不包含图集目录/正常影片A/正常影片B 的正片
curl http://127.0.0.1:12882/api/queue?limit=50

# 5. 把 delete.enabled 改为 true 后重启容器，观察删除日志
docker restart openlist-test
docker logs -f openlist-test
```

验证风控冷却：

```bash
MOCK_RISK=1 python3 tests/mock_openlist.py
# 重新扫描并尝试删除，应出现 990019 软冷却；
# 重启容器后冷却仍然存在。
```

---

## 12. 注意

- `config.json` 中 OpenList 密码为明文。请限制 `data/` 目录权限，不要把配置提交到公开仓库。
- 面板默认账号 `admin` / `admin`，请登录后立即在「设置 → 安全」修改密码，再通过 HTTPS 反向代理对外提供。
- 默认 `activeHours` 为凌晨 `02:00-06:00`；如需全天执行，把数组设为 `[]`。
- 默认根路径是 `/115网盘/国产`，请按自己的网盘结构调整。

---

## 13. License

本项目使用 **GNU Affero General Public License v3.0（AGPL-3.0）**。

- 完整文本见 [LICENSE](LICENSE)
- 如果你修改本项目并通过网络提供服务，需要按 AGPL-3.0 公开对应的源代码
- 引用或分发时请保留版权与许可证声明
