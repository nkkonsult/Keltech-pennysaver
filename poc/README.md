# POC — scripts (API REST PennyLane)

Scripts Python (stdlib `urllib`, aucune dépendance) qui **prouvent la faisabilité** contre le
compte de test. Résultats détaillés : `../docs/03-poc-resultats.md`.

## Prérequis

```powershell
$env:PL_TOKEN = '<firm_api_token>'   # ou charger depuis ../.env
```

## Scripts (dans l'ordre logique)

| Script | Ce qu'il prouve |
|---|---|
| `pl_poc_discover.py` | Liste les dossiers, les exercices (`fiscal_years`), sonde l'endpoint FEC |
| `pl_poc_fec.py` | Chaîne complète : `POST exports/fecs` → poll → download → dépôt « NAS simulé » + checkpoint |
| `pl_poc_attach.py` | Prouve que l'export FEC **n'accepte aucune option « pièces jointes »** (400) |
| `pl_poc_pieces.py` | Cartographie les sous-ressources d'un dossier (factures = 403, `ledger_entries` = 200) |
| `pl_poc_pieces2.py` | Télécharge les **justificatifs** via `ledger_entries.attachment` (13/13) |
| `pl_link.py` | Prouve la jointure **`piece_number` == `PieceRef`** (justif ↔ écriture ↔ FEC) |
| `pl_ratelimit.py` | Mesure le rate limit : **par token**, 25 req/5 s |
| `pl_settings.py` | Paramètres entreprise : paramétrage comptable OK, métadonnées fiscales absentes |
| `pl_changelog.py` | Localise l'endpoint changelog + prouve le **lettrage** (`EcritureLet`) |
| `pl_changelog_probe2.py` | Confirme le canal **Company API v2** (`X-Company-Id`) + scopes par ressource |
| `pl_changelog_v2.py` | Changelog v2 : **pagination curseur**, ordre chrono, opérations |
| `pl_changelog_startdate.py` | `start_date` = date-time ISO8601 + **rétention 28 j pile** |

## Sorties

- `nas_poc/` (gitignoré) : ce que les scripts téléchargent en direct.
- `sample_output/` : **preuves figées** (1 FEC + 13 PDF réels) copiées du POC initial.

## Note

Dossier de test principal : **`100195`**. Compte training PennyLane (non sensible).
Le token est dans `../.env` (gitignoré).
