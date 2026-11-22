#!/usr/bin/env bash
set -euo pipefail

# Агент запускается без root и должен атомарно обновлять конфигурации сервисов.
chown -R frogplug:frogplug \
  /etc/haproxy /etc/caddy /etc/xray /etc/hysteria /etc/frogplug-agent \
  /etc/openflux-node /etc/tproxy-server /etc/mtproxy /etc/supervisor/conf.d \
  /var/lib/frogplug /var/lib/openflux-node

cat > /etc/supervisor/conf.d/mtg.conf <<'EOF'
[program:mtg]
command=/usr/local/bin/mtg run /etc/mtg.toml
user=frogplug
priority=35
autostart=false
autorestart=false
startretries=3
EOF

cat > /etc/supervisor/conf.d/hysteria.conf <<'EOF'
[program:hysteria]
command=/usr/local/bin/hysteria server -c /etc/hysteria/config.yaml
user=frogplug
priority=35
autostart=false
autorestart=false
startretries=3
EOF


exec /usr/bin/supervisord -n -c /etc/supervisor/supervisord.conf
