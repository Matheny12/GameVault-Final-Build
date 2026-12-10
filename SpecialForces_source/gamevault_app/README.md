# GameVault — Web App & Desktop Companion (CS2300 Phase 3, Special Forces)

**Team:** Tyler Matheny & Tejas Jillella  
**Live Deployment:** https://gamevault-tyler-tejas.vercel.app (Vercel + Supabase PostgreSQL)  
**Documentation PDFs:** `../../SpecialForces_report.pdf`, `../../../GameVault_Features_Overview.pdf`, `../../../GameVault_Database_Architecture_and_Design_Choices.pdf`

GameVault is a full-stack Flask + PostgreSQL video game backlog, completion, hardware telemetry, and social companion platform paired with native desktop applications across **Windows, macOS, Linux / SteamOS, and Chromebook**.

See the top-level repository [README](../../README.md) for full route tables, companion details, and environment variable configuration.

## Quick Local Run (from `gamevault_app/`)

```bash
./install.sh
```

Or manually:

```bash
sudo apt-get update && sudo apt-get install -y postgresql python3 python3-venv
sudo -u postgres psql -v ON_ERROR_STOP=1 -f sql/schema.sql
python3 -m venv .venv
. .venv/bin/activate
pip install -r requirements.txt
python app.py
```
