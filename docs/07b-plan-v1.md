# Plan V1 — exécution du brief 07 (rédigé par Fable avant fabrication)

> Répond au §6.1 du brief `07-brief-v1-fable.md` : plan posé AVANT de fabriquer.
> Environnement vérifié : SDK .NET **10.0.300**, Docker **29.2.1** + Compose v5, `.env` avec `PL_TOKEN`.

---

## 1. Structure de la solution

```
Pennysaver.sln
Directory.Build.props            (nullable, implicit usings, TreatWarningsAsErrors=false, LangVersion latest)
Dockerfile                       (multi-stage sdk:10.0 → aspnet:10.0, publie Pennysaver.Web)
docker-compose.yml               (app + postgres:17 + minio avec Object Lock)
src/
  Pennysaver.Core/               entités POCO, interfaces, DTOs API PennyLane, options, exceptions
  Pennysaver.PennyLane/          FirmV1Client + CompanyV2Client + limiteur par token + factory
  Pennysaver.Storage.S3/         S3Storage (IStorage) + factory + arborescence de clés
  Pennysaver.Data/               PennysaverDbContext, migrations Npgsql, AesGcmSecretProtector
  Pennysaver.Worker/             BIBLIOTHÈQUE d'orchestration : backfill, changelog, file de jobs,
                                 planificateur nuit, requêtes monitoring
  Pennysaver.Web/                Blazor Server : héberge l'UI ET les HostedServices du Worker
tests/
  Pennysaver.Core.Tests/         (léger : helpers, slugs)
  Pennysaver.PennyLane.Tests/    (HttpMessageHandler mocké : pagination, 429, poll FEC, curseur)
  Pennysaver.Storage.S3.Tests/   (clés S3, tombstone, config — sans réseau)
  Pennysaver.Data.Tests/         (crypto AES-GCM, chiffrement au repos, isolation clients — SQLite in-memory)
  Pennysaver.Worker.Tests/       (backfill reprenable, dédup, avance curseur, alertes — tout mocké)
  Pennysaver.IntegrationTests/   (RÉEL : PennyLane + MinIO + Postgres, skippé si env absent)
```

**Décision d'hébergement (prise en autonomie)** : `Pennysaver.Worker` est une *bibliothèque* dont
les `HostedService` (file de jobs + planificateur) sont hébergés **dans le processus Web**.
Un seul déployable → « déclencher une sauvegarde » depuis l'UI = enfiler un job en mémoire
(persisté en `RunReport`), pas d'IPC. `docker-compose` monte donc app + postgres + minio (DoD).

**Versions épinglées** (vérifiées au scaffold, restore = première chose exécutée) :
- `Microsoft.EntityFrameworkCore` 10.x, `Npgsql.EntityFrameworkCore.PostgreSQL` 10.x,
  `Microsoft.EntityFrameworkCore.Sqlite` 10.x (tests + option provider)
- `AWSSDK.S3` 4.x (`RequestChecksumCalculation = WHEN_REQUIRED` pour compat MinIO)
- `xunit` 2.9.x, `Microsoft.NET.Test.Sdk`, `NSubstitute`, `Xunit.SkippableFact`

---

## 2. Schéma EF (PostgreSQL, provider-agnostique)

Entités en français (termes métier du brief), colonnes secrets en `bytea`, jamais de clair.

| Entité | Colonnes | Contraintes |
|---|---|---|
| `Client` | Id (Guid), Nom, Actif, CreeLeUtc | |
| `Cabinet` | Id, ClientId (FK), Nom, TokenChiffre `byte[]`, Actif | cascade Client |
| `Dossier` | Id, CabinetId (FK), PlCompanyId `long`, Nom, Actif, DernierBackfillUtc?, BackfillTermine `bool`, ResyncPiecesRequis `bool` | unique (CabinetId, PlCompanyId) |
| `S3Config` | Id, ClientId (FK, **unique** = 1 S3/client), Endpoint, Region, Bucket, AccessKeyChiffre `byte[]`, SecretChiffre `byte[]`, PathStyle `bool`, RetentionJours `int?` | |
| `PieceIndex` | Id, DossierId (FK), PlLedgerEntryId `long`, PieceRef, InvoiceNumber?, EcritureNum?, Date?, Journal?, Tiers?, Montant `decimal?`, S3Key, Sha256, Filename | **unique (DossierId, PlLedgerEntryId)** = clé de dédup |
| `Checkpoint` | DossierId, Ressource `string`, DernierProcessedAtUtc?, DernierCursor?, UpdatedAtUtc | **PK (DossierId, Ressource)** |
| `RunReport` | Id, DossierId (FK), Type (`Backfill`\|`Diff`), DebutUtc, FinUtc?, Statut (`Running`\|`Ok`\|`Ko`), NbPieces, VolumeOctets, Erreurs `text?` | |

`Checkpoint.Ressource` sert aux deux mécanismes :
- backfill : `fec:{fiscalYearId}` (fait/date), `ledger_entries` (DernierCursor = n° de page atteint)
- changelog : `changelog:{resource}` (curseur v2 + dernier processed_at)

Migrations EF **Npgsql** versionnées (déploiement cible). SQLite reste possible : le DbContext ne
contient aucun type Npgsql-spécifique ; les tests Data tournent sur SQLite in-memory (preuve
d'agnosticisme) et le provider est choisi par config (`Database:Provider` = `postgres`|`sqlite`,
SQLite → `EnsureCreated`, documenté).

---

## 3. Contrats d'interface (posés dans Core AU SCAFFOLD, avant le fan-out)

```csharp
public interface ISecretProtector {
    byte[] Protect(string plaintext);
    string Unprotect(ReadOnlySpan<byte> ciphertext);
}
// AES-256-GCM. Format binaire : [version:1][nonce:12][tag:16][ciphertext].
// Clé maître : env PENNYSAVER_MASTER_KEY (base64, 32 octets). Absente → échec au démarrage.

public interface IPennyLaneClientFactory {          // 1 client par token, limiteur PAR TOKEN
    IFirmV1Client CreateFirmV1(string token);
    ICompanyV2Client CreateV2(string token);
}

public interface IFirmV1Client {                    // base /api/external/firm/v1
    Task<IReadOnlyList<PlFiscalYear>> GetFiscalYearsAsync(long companyId, CancellationToken ct);
    Task<PlFecExportJob> CreateFecExportAsync(long companyId, DateOnly start, DateOnly end, CancellationToken ct);
    Task<PlFecExportJob> GetFecExportAsync(long companyId, long exportId, CancellationToken ct);
    Task<PlPage<PlLedgerEntry>> GetLedgerEntriesPageAsync(long companyId, int page, int perPage, CancellationToken ct);
    Task<JsonDocument> GetRawAsync(long companyId, string resource, CancellationToken ct); // journals, ledger_accounts, bank_accounts (snapshots paramétrage)
    Task<Stream> DownloadAsync(string presignedUrl, CancellationToken ct); // SANS Authorization (URL présignée, prouvé POC), à consommer immédiatement (expire 30 min)
}

public interface ICompanyV2Client {                 // base /api/external/v2 + header X-Company-Id
    Task<PlChangelogPage> GetChangelogPageAsync(long companyId, string resource,
        DateTimeOffset? startDate, string? cursor, CancellationToken ct);
}

public interface IStorageFactory { IStorage Create(S3ConnectionSettings s); } // settings = credentials DÉCHIFFRÉS, jamais persistés
public interface IStorage {
    Task EnsureBucketAsync(CancellationToken ct);   // crée si absent : Object Lock activé + versioning
    Task<StoragePutResult> PutAsync(string key, ReadOnlyMemory<byte> content, string contentType, CancellationToken ct);
    Task<bool> ExistsAsync(string key, CancellationToken ct);
    Task<Stream?> GetAsync(string key, CancellationToken ct);
    Task PutTombstoneAsync(string key, TombstoneInfo info, CancellationToken ct); // marqueur `{key}.tombstone.json`, l'objet d'origine est CONSERVÉ
}
```

DTOs PennyLane (formes **prouvées** par le POC, gérer l'enveloppe `fec_export` éventuelle) :
`PlFiscalYear{Id,Start,Finish,Status}`, `PlFecExportJob{Id,Status,FileUrl?}`,
`PlLedgerEntry{Id,Date,Label,InvoiceNumber,PieceNumber,Journal,Attachment{Filename,Url}?}`,
`PlPage<T>{Items,TotalItems,CurrentPage,TotalPages}` (offset v1),
`PlChangelogPage{Items[{Id,Operation,CreatedAt,UpdatedAt,ProcessedAt}],HasMore,NextCursor}`.

**Fichiers < ~50 Mo bufferisés en mémoire** (FEC observé : 244 Ko ; PDF : dizaines de Ko) :
PennyLane → mémoire (sha256 au passage) → S3. **Jamais le disque.** (`ReadOnlyMemory<byte>` dans
`PutAsync` : Object Lock exige un Content-MD5/checksum → il faut le contenu en main de toute façon.)

## 4. Arborescence S3 & flux

```
{cabinet-slug}/{dossier-slug}/
  ├─ {exercice}/fec_{start}_{end}.txt          slug = nom sanitisé + _{PlCompanyId} (stable au renommage)
  ├─ justificatifs/{PieceRef}__{invoice}__{tiers}.pdf     ← au niveau DOSSIER (décision : les
  │      ledger_entries ne sont pas segmentées par exercice ; l'exercice est retrouvable par la date)
  ├─ parametrage/{journals,ledger_accounts,bank_accounts}.json
  ├─ manifest/pieces_index.csv                 (miroir du PieceIndex, réécrit à chaque run — docs/04)
  └─ *.tombstone.json                          (suppressions : marqueur, fichier conservé)
```

**Backfill** (reprenable, par dossier) : RunReport ouvert → snapshots paramétrage → par exercice non
coché : export FEC (créer → poll 3 s → télécharger → S3 → checkpoint `fec:{fyId}`) → ledger_entries
page à page depuis le checkpoint (pièce : dédup par PlLedgerEntryId → download → sha256 → S3 →
PieceIndex, checkpoint après CHAQUE page) → manifest CSV → RunReport fermé (Ok/Ko, nb, volume).

**Changelog** (dès J1, par dossier × 6 ressources accessibles — `products` exclu, 403) :
reprise par curseur mémorisé, sinon `start_date = now − 27 j` (mur à 28) ; consommer jusqu'à
`has_more=false` ; checkpoint après chaque page ; events `insert|update` sur `ledger_entry_lines`
→ `Dossier.ResyncPiecesRequis = true` (le prochain backfill re-balaie ledger_entries, la dédup rend
ça bon marché) ; `delete` → tombstone S3 quand l'id est mappable, sinon consigné dans le RunReport
(limite V1 : l'id changelog de `ledger_entry_lines` est un id de LIGNE, la jointure ligne→écriture
n'est pas prouvée — on ne l'invente pas). 422 `too old` au resume → reset à now−27 j + alerte trou.

**Planificateur** : HostedService, heure configurable (défaut 02:00) → pour chaque dossier actif :
passe changelog + backfill (si incomplet ou resync requis) + ré-export FEC de l'exercice ouvert si
> 30 j. Déclenchement manuel UI → même file (`Channel<BackupJob>`, FIFO, séquentiel en V1).

**Monitoring/alertes** (requêtes sur RunReport + Checkpoint) : dernier run par dossier (statut,
date, nb pièces, volume) ; **alerte trou changelog** : orange > 21 j, rouge ≥ 28 j (irrécupérable →
re-backfill) ; alerte « échecs répétés » : ≥ 2 runs Ko consécutifs ; journal des erreurs récentes.

## 5. UI Blazor Server (2 volets)

- **Config** : liste/CRUD **clients** → par client : **cabinets** (nom + token en champ write-only,
  affiché « défini ✓ », jamais relu en clair dans l'UI), **dossiers** par cabinet (PlCompanyId + nom),
  **S3** (endpoint, région, bucket, access/secret write-only, path-style, rétention) + bouton
  « tester S3 » ; boutons **Backfill** / **Diff** par dossier et « tout sauvegarder » par client.
- **Monitoring** : dashboard client → cabinet → dossier, badges d'alerte, volumétrie, erreurs
  récentes ; rafraîchissement auto (PeriodicTimer + StateHasChanged, naturel en Blazor Server).
- **Cloisonnement** : toute requête de service prend un `clientId` et filtre dessus ; test unitaire
  d'isolation (les données du client B n'apparaissent jamais pour le client A). Pas d'authentification
  en V1 (UI non exposée, localhost — conforme brief) ; à poser comme question à l'humain pour la suite.

## 6. Ordre de fabrication

| Phase | Qui | Quoi | Sortie |
|---|---|---|---|
| 0 | orchestrateur | Plan (ce doc) + **squelette compilable** : sln, 12 csproj, Core COMPLET (entités+interfaces+DTOs), shell DbContext (DbSets), stubs `NotImplementedException`, Dockerfile, compose, README | `dotnet build` vert, commit |
| 1 | 5 sous-agents ∥ | PennyLane / Storage.S3 / Data+crypto / Worker / Web — chacun **confiné à ses répertoires src+tests**, contrats Core **gelés**, tests unitaires verts exigés | 5 composants + tests |
| 2 | 4-5 sous-agents ∥ | **Vérification adversariale** : crypto (nonce, tampering, clé), téléchargements/expiration 30 min, logique curseur (perte d'events, resume, 422), WORM/tombstone/compat MinIO, isolation clients | findings → correctifs |
| 3 | orchestrateur | Intégration : build + tests unitaires complets, compose up, **test réel** (backfill 100195/2023 → FEC+PDF dans MinIO, PieceIndex sha256 ; changelog v2 → curseur persisté), boucle de correction jusqu'au vert, smoke UI | DoD §7 cochée |
| 4 | orchestrateur | `docs/08-v1-resultats.md` (preuves), commits atomiques | fin de run |

Le squelette compilable AVANT le fan-out est la clé de la parallélisation : les agents remplissent
des implémentations derrière des contrats gelés, aucun ne touche le sln ni Core.

## 7. Points de risque identifiés

1. **AWSSDK ↔ MinIO** : checksums par défaut du SDK v4 et Content-MD5 exigé par Object Lock.
   Parade : `RequestChecksumCalculation=WHEN_REQUIRED`, contenu bufferisé, vérif adversariale dédiée.
2. **Forme de réponse FEC** enveloppée ou non (`{...}` vs `{"fec_export":{...}}`) : gérer les deux (prouvé POC).
3. **`file_url`/`attachment.url` expirent 30 min** : téléchargement immédiat dans la même passe, jamais stocké pour plus tard.
4. **429** : honorer `retry-after` (3 s) + limiteur sliding window 25/5 s PAR TOKEN (`System.Threading.RateLimiting`).
5. **Curseur changelog après > 28 j** : le resume peut partir en 422 → reset contrôlé + alerte (pas de crash, pas de trou silencieux).
6. **Breaking changes PennyLane juillet 2026** (offset→cursor v1) : pagination isolée derrière `IFirmV1Client`, DTO `PlPage` prêt à accueillir un curseur.
7. **Ports hôte** : Postgres compose sur **5433** (éviter un pg local), MinIO 9000/9001 — vérifiés à l'intégration.
8. **Blazor + jobs dans le même process** : un job long ne doit pas bloquer l'UI → tout async, file bornée, CancellationToken partout.
9. **Suppression non observée en réel** (`operation: delete`, aucun cas sur le compte test) : le code la gère, le test unitaire la simule, l'intégration ne peut pas la prouver — consigné dans 08.

## 8. Vérification (§5 du brief — evidence before assertions)

- Unitaires : crypto (roundtrip, tamper, mauvaise clé, nonce unique), limiteur (26ᵉ requête retardée),
  429/retry-after, poll FEC, pagination offset + curseur, dédup PieceIndex, reprise backfill
  mi-parcours, avance + persistance curseur, alerte trou, isolation clients, **aucun secret en clair
  en base** (lecture brute de la colonne).
- Intégration réelle (SkippableFact si `PL_TOKEN`/services absents) : compose up → backfill
  100195 exercice 2023 → assertions MinIO (FEC commence par `JournalCode`, PDF commence par `%PDF`,
  PieceIndex.sha256 non vide) → passe changelog `ledger_entry_lines` → Checkpoint persisté, 2ᵉ passe OK.
- Reproductible : README → `docker-compose up -d postgres minio` puis `dotnet test`.
