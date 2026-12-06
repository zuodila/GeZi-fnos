# GeZi 飞牛版 —— Web 服务镜像（多阶段构建）
# 编译期用 SDK，运行期只带 ASP.NET Core runtime，镜像小、攻击面小。
# 源码遵循原项目 AGPL-3.0 许可，本改造仅做 net48 → net8 平台适配。

FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY Compat/ ./Compat/
COPY GeZi.Core/ ./GeZi.Core/
COPY GeZi.Providers/ ./GeZi.Providers/
COPY GeZi.DownloadEngine/ ./GeZi.DownloadEngine/
COPY GeZi.Cli/ ./GeZi.Cli/
COPY GeZi.Web/ ./GeZi.Web/
RUN dotnet publish GeZi.Web/GeZi.Web.csproj -c Release -o /out --nologo && \
    dotnet publish GeZi.Cli/GeZi.Cli.csproj -c Release -o /out-cli --nologo

FROM mcr.microsoft.com/dotnet/aspnet:8.0
WORKDIR /app
COPY --from=build /out/ /app/
COPY --from=build /out-cli/ /app/cli/

# 磁力下载后端：内置 transmission-daemon。
# 选它而不是 aria2 的原因见 docker-entrypoint.sh —— aria2 不支持 MSE/PE 加密，
# 现在的 BT 网络里几乎握不上手。Debian 官方源在本网络不可达，换阿里云镜像再装。
RUN rm -f /etc/apt/sources.list.d/debian.sources /etc/apt/sources.list && \
    printf 'deb https://mirrors.aliyun.com/debian bookworm main\ndeb https://mirrors.aliyun.com/debian-security bookworm-security main\n' > /etc/apt/sources.list && \
    apt-get update -qq && \
    apt-get install -y --no-install-recommends transmission-daemon transmission-cli ca-certificates && \
    apt-get clean && rm -rf /var/lib/apt/lists/* && \
    transmission-daemon --version | head -1

COPY docker-entrypoint.sh /app/docker-entrypoint.sh
RUN chmod +x /app/docker-entrypoint.sh && mkdir -p /app/data /app/downloads

ENV GEZI_DATA=/app/data \
    GEZI_DOWNLOADS=/app/downloads \
    GEZI_DOWNLOADS_HOST=/opt/gezi/downloads \
    BT_RPC=http://127.0.0.1:9091/transmission/rpc \
    ASPNETCORE_URLS=http://0.0.0.0:8080 \
    TZ=Asia/Shanghai
VOLUME ["/app/data", "/app/downloads"]
EXPOSE 8080
ENTRYPOINT ["/app/docker-entrypoint.sh"]
