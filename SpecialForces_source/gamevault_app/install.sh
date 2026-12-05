#!/usr/bin/env bash
# GameVault installer for Ubuntu/Debian (tested on Ubuntu 24.04).
# Installs PostgreSQL + Python deps, builds the database from schema.sql, and starts the app.
set -euo pipefail
cd "$(dirname "$0")"
sudo apt-get update
sudo apt-get install -y postgresql python3 python3-venv
sudo service postgresql start || sudo systemctl start postgresql
python3 -m venv .venv
. .venv/bin/activate
pip install -r requirements.txt
# Build a fresh database (drops any existing 'gamevault' database)
SCHEMA=sql/schema.sql; [ -f "$SCHEMA" ] || SCHEMA=../sql/schema.sql
sudo -u postgres psql -v ON_ERROR_STOP=1 -f "$SCHEMA"
echo "Starting GameVault on http://localhost:5000"
python app.py
