#!/usr/bin/env bash
set -e
pkill -f '[m]ock_openlist.py' 2>/dev/null || true
cd "$(dirname "$0")"
setsid nohup python3 mock_openlist.py > /tmp/mock_openlist.log 2>&1 < /dev/null &
sleep 1
cat /tmp/mock_openlist.log
curl -s --max-time 3 http://127.0.0.1:18090/_health || true
echo
