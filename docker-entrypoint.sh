#!/bin/sh
# GeZi 飞牛版启动脚本
# 1) 拉起内置的 transmission-daemon（磁力/BT 后端，RPC 只监听本机）
# 2) 前台运行 Web 服务
set -e

DATA_DIR="${GEZI_DATA:-/app/data}"
DOWNLOADS="${GEZI_DOWNLOADS:-/app/downloads}"
TR_DIR="$DATA_DIR/transmission"
mkdir -p "$TR_DIR" "$DOWNLOADS/磁力"

# 磁力为什么用 Transmission 而不是 aria2：
# aria2 的 BT 实现不支持 MSE/PE 协议加密，而现在的客户端大多只接受加密连接，
# 实测「能连上 peer、握手后立刻全部断开、元数据永远拿不到」。
# Transmission 的协议栈对加密/DHT/PEX 支持完整，同一磁力十几秒就能出元数据和速度。

# 配置每次启动重写：Transmission 运行中会自己改写 settings.json，
# 不重置的话端口、下载目录、认证这些关键口径会被历史值带走。
cat > "$TR_DIR/settings.json" <<EOF
{
    "rpc-enabled": true,
    "rpc-bind-address": "127.0.0.1",
    "rpc-port": 9091,
    "rpc-authentication-required": false,
    "rpc-whitelist-enabled": false,
    "rpc-host-whitelist-enabled": false,
    "download-dir": "$DOWNLOADS/磁力",
    "incomplete-dir-enabled": false,
    "start-added-torrents": true,
    "rename-partial-files": false,
    "trash-original-torrent-files": false,
    "peer-port": 51413,
    "peer-port-random-on-start": false,
    "port-forwarding-enabled": false,
    "dht-enabled": true,
    "pex-enabled": true,
    "lpd-enabled": false,
    "utp-enabled": true,
    "encryption": 1,
    "download-queue-enabled": true,
    "download-queue-size": 5,
    "seed-queue-enabled": false,
    "ratio-limit": 0,
    "ratio-limit-enabled": true,
    "idle-seeding-limit": 1,
    "idle-seeding-limit-enabled": true,
    "blocklist-enabled": false,
    "watch-dir-enabled": false,
    "message-level": 2
}
EOF

transmission-daemon --config-dir "$TR_DIR" > "$DATA_DIR/transmission.out" 2>&1 || true
echo "[gezi] transmission started (rpc 127.0.0.1:9091, bt 51413, dir $DOWNLOADS/磁力)"

exec dotnet /app/gezi-web.dll
