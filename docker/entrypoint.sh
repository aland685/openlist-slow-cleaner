#!/bin/sh
set -e

# 首次启动时把镜像里的配置范本复制到数据卷，用户不用手动准备文件。
if [ ! -f /data/config.json ]; then
  if [ -f /app/defaults/config.example.json ]; then
    cp /app/defaults/config.example.json /data/config.json
    echo "[init] 已创建 /data/config.json（可在网页面板或直接编辑该文件）"
  fi
fi

for f in keywords.txt extensions.txt; do
  if [ ! -f "/data/$f" ] && [ -f "/app/defaults/$f" ]; then
    cp "/app/defaults/$f" "/data/$f"
    echo "[init] 已创建 /data/$f"
  fi
done

exec dotnet OpenList.Web.dll
