# 部署指南

从零把 GeZi 飞牛版跑起来：Docker（fnOS / Debian / Ubuntu / 群晖等均可）。

## 0. 准备

| 项 | 要求 |
|---|---|
| 主机 | 任意能跑 Docker 的 Linux（x86_64 / arm64 均可） |
| Docker | 20.10+（含 compose 插件） |
| 磁盘 | 一个放下载文件的目录（建议大容量盘） |
| 架构说明 | 多阶段构建：编译期用 .NET SDK 镜像，运行镜像 ≈ 90MB（aspnet 运行时 + Transmission） |

## 1. 克隆并启动

```bash
git clone https://github.com/zuodila/GeZi-fnos.git
cd GeZi-fnos
cp docker-compose.example.yml docker-compose.yml
```

编辑 `docker-compose.yml`：

1. 把两处 `/你的下载目录` 改成宿主机上的真实下载路径（两处必须一致）；
2. 把 `GEZI_AUTH=用户名:密码` 改成你自己的口令；
3. 需要改 Web 端口时改 `ASPNETCORE_URLS`。

然后：

```bash
docker compose up -d --build
```

首次构建约 3~5 分钟（要拉 SDK 镜像 + 编译）。完成后访问：

```
http://NAS的IP:8139
```

输入 `GEZI_AUTH` 配置的账号口令即可进入。

## 2. 配置网盘账号

进入「**账号**」页：

| 网盘 | 凭证 | 获取方式 |
|---|---|---|
| 夸克 | Cookie（`__puus=...`） | 浏览器登录夸克网页版后从请求头复制；或用页面上的**扫码登录** |
| UC | Cookie（`__puus=...`） | 与夸克同流程 |
| 阿里云盘 | `refresh_token` + 可选设备参数 | 按页面提示 |
| 迅雷云盘 | `pan_token` + `deviceid` 等 | 按页面提示（部分场景需验证码） |

凭证使用 AES-GCM 加密后落盘（`enc:v1:` 前缀，文件权限 600），**不会明文存储**。

> ⚠️ **密钥与数据必须同卷**：`GEZI_SECRET_KEY_FILE` 默认在 `/app/data/secret.key`。
> 它加密着所有已保存凭证——如果把它放在容器层（未挂载），`docker compose up --force-recreate`
> 一次密钥就换了，所有旧密文解不开，界面表现为"全部未配置"。模板里已经把密钥放进 data 卷，别改出去。

配置完可点「保存账号」，页面会自动做登录态校验并显示昵称；下载页顶部也会有登录状态提示。

## 3. 下载

1. 「下载」页粘贴分享链接（支持带口令的链接），点「解析」；
2. 勾选文件（勾文件夹 = 递归选中整个目录，保留子目录结构），点「下载选中」或「下载全部」；
3. 「任务」页看进度：真实连接数、速度、排队/冷却状态一目了然；单任务可暂停/继续/取消；
4. 「文件」页浏览下载结果，直接下载到手机 / 电脑。

**磁力下载**：「下载」页切到「磁力下载」分段，粘贴 `magnet:` 链接（或裸 40 位 hash）即可。
磁力由内置的 Transmission 处理，落盘到下载目录的 `磁力/` 子目录，与网盘下载互不干扰。

## 4. 安全暴露（可选）

只在家里的局域网用，设了 `GEZI_AUTH` 就够了。要暴露到公网，建议再加一层 TLS：

```nginx
# 反向代理示例（Nginx）
server {
    listen 28443 ssl;
    server_name gezi.example.com;
    ssl_certificate     /path/fullchain.pem;
    ssl_certificate_key /path/privkey.pem;

    location / {
        proxy_pass http://127.0.0.1:8139;
        proxy_set_header Host $host;
        proxy_set_header Authorization $http_authorization;  # 透传 Basic Auth
        proxy_read_timeout 300s;
    }
}
```

BT 端口（51413/TCP+UDP）只在需要改善 BT 连通性时在路由器上做端口转发。

## 5. 升级与备份

```bash
# 升级：拉新代码重建
git pull && docker compose up -d --build

# 备份：只需要 data 目录（含凭证数据库、密钥、Transmission 配置）
tar czf gezi-data-backup.tar.gz data/
```

## 6. 常见问题

**页面一直提示"还没配置网盘凭证"**
→ 账号页还没配置，或密钥换了导致旧凭证解不开（见上文密钥同卷说明）。重新配置即可。

**任务总是 0% 或速度极低**
→ 大概率是账号侧限速，不是引擎问题。判断方法：单连接只有几十 KB/s 时，引擎会用多连接堆总速度；
如果界面里连接数能起来但速度仍低，说明是账号配额，等一段时间再试比反复重试有效。
一次下 1~2 个文件通常比 6 个同时下更快（`GEZI_MAX_JOBS=1` 的意义就在这里）。

**分享解析 401 / 403，但账号页显示登录正常**
→ 多半是分享链接权限或服务端风控，不是掉线。看「设置 → 查看日志」里的原始响应：
响应体是 JSON 业务码 = 权限问题；是 base64 密文 = 风控拦截。稍等再试。

**磁力没有速度**
→ 看界面「x 连接 · y 做种」：做种 0 = 暂时没人；有连接但没速度 = 网络环境限制了
tracker/DHT（磁力自带的 tracker 决定成败）。

**容器重启后任务丢了 / 从 0 重下**
→ 确认 data 卷与下载目录都做了挂载。断点续传依赖磁盘上保留的 `.geziresume` /
`.gezi-parts-*` 文件，重新提交同名文件会自动续传。

**想看引擎日志**
→ `docker logs gezi`，或设置页「查看日志」。`GEZI_DEBUG=1` 打开分片级日志（量很大，排障用完记得关）。
