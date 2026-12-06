# syntax=docker/dockerfile:1

FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src

# 先复制项目文件，利用 Docker 层缓存恢复依赖
COPY src/OpenList.Core/OpenList.Core.csproj src/OpenList.Core/
COPY src/OpenList.Web/OpenList.Web.csproj src/OpenList.Web/
RUN dotnet restore src/OpenList.Web/OpenList.Web.csproj

COPY src/ src/
RUN dotnet publish src/OpenList.Web/OpenList.Web.csproj \
    -c Release -o /app /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:8.0

WORKDIR /app
COPY --from=build /app .

# 配置范本：首次启动由 entrypoint 复制到 /data
COPY docker/entrypoint.sh /app/entrypoint.sh
COPY data/config.example.json data/keywords.txt data/extensions.txt /app/defaults/

ENV ASPNETCORE_URLS=http://+:12882 \
    HTTP_PORTS=12882 \
    OPENLIST_DATA=/data \
    OPENLIST_CONFIG=/data/config.json \
    TZ=Asia/Shanghai \
    DOTNET_RUNNING_IN_CONTAINER=true

RUN chmod +x /app/entrypoint.sh \
    && mkdir -p /data \
    && chown -R app:app /app /data
USER app
VOLUME ["/data"]
EXPOSE 12882

HEALTHCHECK --interval=30s --timeout=5s --start-period=20s --retries=3 \
    CMD bash -c 'exec 3<>/dev/tcp/127.0.0.1/12882' || exit 1

ENTRYPOINT ["/app/entrypoint.sh"]
