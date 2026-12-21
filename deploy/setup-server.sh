#!/usr/bin/env bash
# One-time setup of a fresh Lightsail Ubuntu 24.04 server for the Bot Report API (docs/05-hosting.md).
# deploy.ps1 -Setup uploads this folder and runs it:  sudo bash setup-server.sh api.example.com
# Safe to run again: it only adds what's missing and never touches the data or the secrets file's values.
set -euo pipefail

DOMAIN="${1:?Usage: sudo bash setup-server.sh api.example.com}"
HERE="$(cd "$(dirname "$0")" && pwd)"

echo "==> Updates, automatic security updates, Caddy"
apt-get update -y
DEBIAN_FRONTEND=noninteractive apt-get upgrade -y
DEBIAN_FRONTEND=noninteractive apt-get install -y unattended-upgrades caddy curl
dpkg-reconfigure -f noninteractive unattended-upgrades

echo "==> Service user and folders"
id botreport >/dev/null 2>&1 || useradd --system --no-create-home --shell /usr/sbin/nologin botreport
install -d -o root -g root -m 755 /opt/botreport
install -d -o botreport -g botreport -m 700 /var/lib/botreport
install -d -o root -g botreport -m 750 /etc/botreport

if [ ! -f /etc/botreport/secrets.env ]; then
  install -o root -g botreport -m 640 "$HERE/secrets.env.example" /etc/botreport/secrets.env
  echo "    Created /etc/botreport/secrets.env: fill it in with  sudo nano /etc/botreport/secrets.env"
fi

echo "==> systemd service"
install -o root -g root -m 644 "$HERE/botreport.service" /etc/systemd/system/botreport.service
systemctl daemon-reload
systemctl enable botreport

echo "==> Caddy for https://$DOMAIN"
sed "s/api\.YOUR-DOMAIN/$DOMAIN/" "$HERE/Caddyfile" > /etc/caddy/Caddyfile
systemctl enable caddy
systemctl reload caddy || systemctl restart caddy

echo
echo "Done. Next:"
echo "  1. sudo nano /etc/botreport/secrets.env   (SearchApi key, Expo token)"
echo "  2. Deploy the API from your PC:  .\\deploy\\deploy.ps1 ..."
