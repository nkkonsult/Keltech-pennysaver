# V1 — résultats du run autonome (08/07/2026)

> Exécution de bout en bout du brief `07-brief-v1-fable.md` par Fable 5 (ultracode), seul,
> sur la branche `v1-fable-autonome`. Méthode suivie : plan écrit (`07b`) → squelette compilable →
> **fabrication parallèle** (5 sous-agents) → **vérification adversariale** (5 vérificateurs,
> 23 findings) → correctifs (4 sous-agents) → **test d'intégration réel** → ce document.

---

## 1. Ce qui marche — avec preuves exécutées

### 1.1 Test d'intégration RÉEL (PennyLane + MinIO + PostgreSQL) ✅

`dotnet test tests/Pennysaver.IntegrationTests` — exécuté **4 fois vertes** (avant correctifs
adversariaux, après, puis 2 fois en fin de run dont une via le `dotnet test` global de la
solution : **141 tests verts en 28 s**). Sortie réelle d'une exécution :

```
RunReport backfill : statut=Ok pièces=13 volume=684625 o erreurs=aucune
PieceIndex : 13 pièces indexées
MinIO pennysaver-it-20260708-180107 : 18 objets
FEC vérifié : cabinet-test/dossier-test-kamal-choubrik_100195/2023/fec_2023-01-01_2023-12-31.txt
              (244425 o, commence par 'JournalCode')
PDF vérifiés : 13 justificatifs (magic %PDF contrôlé sur le premier)
Object Lock vérifié : mode=COMPLIANCE jusqu'au 2026-07-09 18:01:14Z
RunReport diff : statut=Ok erreurs=aucune
Checkpoint changelog persisté : cursor=présent processed_at=2026-06-28 04:00:17Z
2e passe changelog OK (reprise sur curseur, checkpoint mis à jour)
```

Concrètement, contre le compte de test PennyLane (dossier **100195**, exercice **2023**) :
- **Un vrai FEC** (244 Ko, 18 colonnes, première colonne `JournalCode`) est dans MinIO — même
  taille que celui du POC (docs/03 §1).
- **13 vrais PDF** de justificatifs (les mêmes 13 que le POC), magic `%PDF` contrôlé, nommés
  `{PieceRef}__{invoice}__{plLedgerEntryId}.pdf` (ex. `RH7GHONHJ9__F-2026-257__…`).
- **`PieceIndex` peuplé** : 13 lignes, sha256 de 64 hex non vides, clés S3, dédup par
  `(DossierId, PlLedgerEntryId)`.
- **WORM prouvé** : bucket créé avec Object Lock + versioning, chaque objet porte une rétention
  **COMPLIANCE** (+ rétention par défaut posée sur le bucket), `GetObjectRetention` le confirme.
- **Changelog v2 réel** : passe complète sur les 6 ressources, checkpoint
  `changelog:ledger_entry_lines` persisté (curseur + processed_at), **2ᵉ passe en reprise sur
  curseur** sans erreur. Snapshots de paramétrage (journals, ledger_accounts, bank_accounts)
  et manifest CSV également dans MinIO (18 objets au total).

Reproductible : `docker compose up -d postgres minio` puis `dotnet test` (skippé proprement si
`PL_TOKEN` ou les services manquent). Cf. README §« V1 — lancer l'application ».

### 1.2 Build, tests unitaires ✅

- `dotnet build Pennysaver.slnx` : **13 projets, 0 erreur, 0 warning**.
- **140 tests unitaires verts** : PennyLane 26, Storage.S3 25, Data 41, Worker 47, Core 1.
  Couverture des points imposés par le brief §5.1 : client PennyLane mocké (poll FEC avec les
  deux formes de réponse, pagination, 429/retry-after honoré, X-Company-Id, format start_date),
  chiffrement (roundtrip, altération, mauvaise clé, nonce unique, **lecture SQL brute de la
  colonne sans trace du clair**), index/dédup, limiteur par token (26ᵉ requête retardée,
  registres par token), reprise mi-parcours, curseur changelog, alertes, cloisonnement A/B.

### 1.3 docker-compose ✅

`docker compose up -d --build` monte **app (UI :8080) + PostgreSQL (:5433) + MinIO (:9010/:9011,
Object Lock)** — tous les ports bindés sur **127.0.0.1** uniquement. L'app applique ses migrations
au démarrage, valide la clé maître (échec immédiat et actionnable si absente/invalide) et lance
l'exécuteur de jobs + le planificateur nocturne (02:00).

### 1.4 UI Blazor Server ✅

- **Config** (`/config`) : CRUD clients → cabinets (token write-only, jamais réaffiché, bouton
  « tester le token »), dossiers (ajout manuel ou import depuis PennyLane), S3 par client
  (credentials write-only, bouton « tester S3 », avertissement si rétention vide), déclenchement
  Backfill/Diff par dossier et « tout sauvegarder » par client.
- **Monitoring** (`/`) : états par client/cabinet/dossier (dernier run, statut, nb pièces,
  volume transféré, dernier changelog), **alertes** (orange > 21 j de trou changelog, rouge ≥ 28 j
  = mur de rétention PennyLane ; échecs consécutifs), erreurs récentes dépliables, rafraîchissement
  automatique 5 s.
- Parcours vérifié : voir §1.5.

### 1.5 Parcours UI de bout en bout ✅ (exécuté au navigateur, app réelle)

Déroulé en vrai dans Chrome contre l'app qui tourne (base PostgreSQL du compose) :

1. **Création de plusieurs clients** : « AVEIA (démo UI) » et « Client-B (témoin isolation) ».
2. **Cabinet + token** (AVEIA) : token saisi en champ password, affiché ensuite « token défini ✓ »
   — jamais réaffiché (write-only prouvé à l'écran). Token volontairement invalide pour la démo
   d'erreur (le vrai token ne transite jamais par l'agent d'automatisation).
3. **Dossier** ajouté manuellement (PlCompanyId 100195).
4. **S3** : endpoint `http://minio:9000`, bucket, credentials MinIO factices, rétention 1 j →
   « **Connexion S3 OK ✓** » (bouton Tester) → « Configuration S3 enregistrée ✓ » ; au rechargement,
   « Access key (configurée ✓) / Secret (configuré ✓) », valeurs jamais réaffichées.
5. **Backfill lancé depuis l'UI** (AVEIA, token invalide) : « Job Backfill enfilé » → le Monitoring
   affiche **Backfill Ko** avec l'erreur exploitable en clair dans « Erreurs récentes » :
   `PennyLane HTTP 401 : {"status":401,"error":"The access token is invalid"}` — la chaîne
   job → run → rapport → alerte fonctionne.
6. **Backfill RÉEL vert depuis l'UI** : sur le client créé par le test d'intégration (token réel
   chiffré en base — jamais manipulé pendant le parcours), clic « Backfill » → « Job Backfill
   enfilé » → le Monitoring passe à **« Terminé » / Backfill Ok**, 13 pièces, **2,3 Mo** transférés
   (cette passe complète a réellement exporté les FEC des exercices restants — 2021, 2022,
   ouverts — en plus du 2023 déjà couvert, dédup des 13 pièces à l'œuvre).
7. **Isolation inter-clients** : la page du Client-B reste entièrement vierge (aucun cabinet,
   formulaire S3 vide) après la configuration complète d'AVEIA — aucune fuite d'état.
8. **Suppression en deux temps** : « Supprimer » → « Confirmer la suppression »/« Annuler » avec
   avertissement explicite (« les données déjà sauvegardées dans S3 ne sont pas touchées ») —
   utilisée pour purger deux clients de test obsolètes, cascade DB propre.

Au passage, deux ajustements issus du parcours : le test d'intégration réutilise désormais la
clé maître du `.env` quand elle existe (ses entités restent exploitables par l'app locale — le
cas « clés mélangées » est précisément ce que le canari de démarrage signale), et la sonde TCP
du test vise `127.0.0.1` (les services compose sont bindés loopback IPv4 uniquement depuis le
correctif sécurité, la résolution IPv6 de `localhost` faisait rater la détection).

---

### 1.6 Extension du 09/07 après-midi : GED + grand livre analytique ✅

À la découverte de l'endpoint GED (§5 pt 5, docs/03 §9), la sauvegarde a été étendue le jour même,
avec **options par client** (cases dans la fiche client, activées par défaut) :

- **GED** : balayage curseur de `dms/files`, miroir de l'arborescence d'origine sous
  `{dossier}/ged/…/{nom}__{idFichier}.{ext}`, index `GedIndex` (dédup par id de fichier,
  re-téléchargement quand le `updated_at` PennyLane change), manifest `ged_index.csv`, reprise
  mi-balayage par checkpoint.
- **Grand livre analytique** : export asynchrone par exercice (même modèle que le FEC, mêmes
  règles de ré-export à la clôture), fichier **xlsx** natif PennyLane.

Preuve exécutée (test d'intégration réel, 48 s, vert) :

```
RunReport backfill : statut=Ok pièces=62 volume=41831341 o erreurs=aucune
GED : 48 objets sous ged/ — GedIndex : 48 lignes, sha256 et chemins GED remplis
Grand livre vérifié : .../2023/grand_livre_2023-01-01_2023-12-31.xlsx (195020 o, magic PK zip/xlsx)
```

Bilan tests après extension : **159 unitaires verts** (+19) + le test réel étendu.
Limite connue : le **changelog GED** (`/changelogs/dms_files`) exige le scope `dms_files:readonly`
absent du token de test → l'incrémental GED se fait par re-balayage du listing (dédup
`updated_at`), efficace à cette volumétrie ; scope à inclure dans le token de prod (P2).

---

## 2. Vérification adversariale : 23 findings, tous traités

5 vérificateurs indépendants (crypto, streaming/téléchargements, curseur changelog, WORM S3,
isolation clients) ont attaqué le code après fabrication. **1 critique, 8 majeurs, 14 mineurs** —
plusieurs prouvés par exécution. Tous corrigés (commit `4eaf602`), sauf 4 assumés/documentés (§4).
Les plus importants :

| Finding | Pourquoi c'était grave | Correctif |
|---|---|---|
| **FEC figé après clôture** (critique) | Un exercice exporté « open » puis clôturé n'était JAMAIS ré-exporté → écritures de clôture absentes de la sauvegarde, à vie, silencieusement | Checkpoint FEC porte `{statut}\|{sha256}` ; un exercice clos dont l'export date d'avant la clôture est ré-exporté une dernière fois |
| **Checksum SDK orphelin** (majeur, prouvé par capture HTTP) | `ChecksumAlgorithm=SHA256` + `WHEN_REQUIRED` envoie un en-tête sans valeur : MinIO tolère, **AWS S3 réel aurait rejeté 100 % des puts Object Lock** | `ChecksumSHA256 = base64(SHA256(contenu))` posé sur tous les puts (intégrité vérifiée côté serveur) |
| **Alerte trou changelog jamais déclenchable** (majeur) | Fraîcheur agrégée en `Max` sur les 6 ressources : une ressource sans événement (bumpée chaque nuit) masquait un curseur périmé → le mur des 28 j passait sans alerte | `Min` : le dossier est aussi frais que sa ressource la plus en retard |
| **Pièces en échec jamais retentées** (majeur) | Échec de téléchargement consigné mais page checkpointée et resync remis à false → trou définitif avec rapport « Ok » | Échecs comptés ; `ResyncPiecesRequis` reste levé → re-passe nocturne (dédup = bon marché) |
| **Pièces remplacées jamais re-sauvegardées** (majeur) | La dédup court-circuitait le re-balayage demandé par les events `update` | En resync : re-téléchargement + comparaison sha256 → nouvelle version si différent |
| **Fuite d'état inter-clients dans l'UI** (majeur) | Blazor réutilise l'instance du composant : le formulaire S3 du client A pouvait s'afficher (et s'enregistrer !) chez le client B | Réinitialisation complète de l'état transient au changement de route |
| **Ports compose sur 0.0.0.0** (majeur) | UI sans auth + Postgres + MinIO exposés au réseau | Tous les ports bindés `127.0.0.1` |
| Timeout HTTP = annulation (majeur) | Un timeout récurrent (grosse pièce) rendait le backfill à jamais Ko | Timeout = erreur partielle, seule l'annulation réelle se propage |
| Collision de clés S3 (majeur) | Deux pièces pouvaient partager une clé → mauvais document restitué | Clé unique par construction : `{PieceRef}__{invoice}__{plLedgerEntryId}{ext}` |
| OOM sur gros FEC (majeur) | 500 Mo → ~1,5 Go de pics mémoire | Plafond configurable (200 Mo par défaut) + copies éliminées |

Et 14 mineurs corrigés, dont : contenu vide rejeté (sinon indexé irréparable), URLs présignées
rafraîchies si une page dure > 20 min, **canari de clé maître** au démarrage (rotation de clé →
message explicite au lieu d'erreurs cryptiques par job), `CanConnect` via HeadBucket (compatible
credentials scopés bucket), refus d'un bucket pré-existant **sans** Object Lock (sinon le produit
croyait sauvegarder en WORM sans immuabilité), `ToString` des settings S3 sans secrets, culture
invariante des clés, requêtes monitoring bornées (SQL, fenêtre 90 j).

---

## 3. Décisions prises en autonomie

1. **Worker hébergé dans le processus Web** (bibliothèque + HostedServices) : un seul déployable,
   déclenchement UI → file en mémoire, état durable en base. « Job planifiable » = planificateur
   à 02:00 configurable (`Worker:HeureNocturne`, TimeSpan).
2. **Justificatifs au niveau dossier** (`…/justificatifs/`), pas par exercice : `ledger_entries`
   n'est pas segmentée par exercice ; l'exercice se retrouve par la date (index/manifest).
3. **Nommage des pièces** : `{PieceRef}__{invoice}__{plLedgerEntryId}{ext}` — l'id d'écriture
   remplace le `{tiers}` de la convention POC (indisponible via `ledger_entries` en V1) et rend
   la clé unique par construction ; l'extension suit le fichier d'origine (scans jpg/png).
4. **Réaction aux events changelog** : les events `ledger_entry_lines` lèvent un flag de resync
   par dossier → le backfill nocturne re-balaie (dédup + comparaison sha256 pour les remplacements).
   Pas de relecture ciblée par id : l'id changelog est un id de **ligne**, la jointure
   ligne→écriture n'est pas exposée par l'API (fait POC, non contourné).
5. **`operation: delete`** : consigné dans le RunReport ; **aucun tombstone posé en V1** pour
   `ledger_entry_lines` (id non mappable vers une clé S3). `IStorage.PutTombstoneAsync` est
   implémenté et testé, prêt pour les ressources mappables (V1.x).
6. **SQLite = provider de test** (prouvé par les 41 tests Data + tests Worker sur SQLite
   in-memory) ; PostgreSQL = déploiement (migrations EF versionnées, appliquées au démarrage).
7. **Sécurité par défaut** : ports compose sur loopback, rétention Object Lock recommandée dans
   l'UI, canari de clé maître, `.gitignore` durci (`secrets*` → motifs ancrés, il excluait
   silencieusement des fichiers de code légitimes).

## 4. Limites assumées (documentées, non corrigées en V1)

- **Pas d'authentification UI** : conforme au brief (« non exposée publiquement par défaut ») —
  loopback only. À trancher avant tout déploiement VPS (reverse-proxy + auth ? VPN ?) — cf. §5.
- **Volume affiché = cumul transféré** (fenêtre 90 j), pas la taille réelle du bucket (libellé
  explicite dans l'UI). Version exacte = colonne `Octets` dans `PieceIndex` + taille des FEC (V1.x).
- **Pas de purge automatique des `RunReport`** (les requêtes sont bornées à 90 j ; la table
  grossit). Purge nocturne à ajouter (V1.x).
- **`EstTropAncien` = tout 422** du changelog (l'API ne distingue pas par code) : un futur 422
  d'une autre nature déclencherait un reset de curseur à tort (bénin : re-fenêtre 27 j + alerte).
- **`Tiers` et `Montant` vides** dans `PieceIndex`/manifest : `ledger_entries` ne les expose pas.
  Enrichissement possible par jointure FEC (`PieceRef` → lignes) en V1.x.
- **Import PennyLane limité à la page 1 (50 dossiers)** dans l'UI (indiqué à l'écran). Pagination
  complète triviale à ajouter ; le compte AVEIA réel a ~4000 dossiers → à faire en V1.x.

## 5. Questions laissées à l'humain — réponses du 09/07/2026 (cf. docs/06, décisions 9-11)

1. **Authentification de l'UI** → ✅ tranché : **Caddy en reverse proxy** (auth + HTTPS), app
   maintenue sur loopback.
2. **Rétention Object Lock** → ✅ tranché : **10 ans (3650 j), bucket au nom d'AVEIA**. Le verrou
   protège au niveau API S3 ; un compte fournisseur résilié est supprimé malgré le lock — le
   client propriétaire porte son propre risque d'arrêt de paiement (détail : docs/06 décision 10).
3. **Chiffrer aussi PostgreSQL au repos ?** — encore ouvert (dépend de l'hébergement retenu,
   P7 docs/06 : fournisseur/région à choisir).
4. **Rotation de `PENNYSAVER_MASTER_KEY`** → ✅ tranché : outil de re-chiffrement **reporté V1.x** ;
   procédure V1 = re-saisie des secrets dans l'UI ; la clé maître doit être conservée dans un
   gestionnaire de mots de passe (clé perdue = secrets irrécupérables).
5. **Products / GED pure** → ✅ statu quo confirmé pour la V1. **Mise à jour 09/07 après-midi** :
   la GED a finalement été trouvée et prouvée (`GET /companies/{id}/dms/files` — le chemin est
   `dms/files` avec un slash, d'où les 404 initiaux ; listing + arborescence + téléchargement
   binaire OK sur 100195, cf. docs/03 §9). Sa sauvegarde (miroir de l'arborescence vers S3) est
   la candidate naturelle V1.x ; le changelog GED demande le scope `dms_files:readonly` sur le
   token de prod.

## 6. Chiffres du run

- **Commits** : 11 commits atomiques sur `v1-fable-autonome` (aucun merge sur `main`).
- **Code** : 6 projets src + 6 projets de tests, ~8 500 lignes ajoutées.
- **Tests** : `dotnet test` global = **141 verts** (140 unitaires + 1 intégration réelle,
  4 exécutions vertes du test réel au fil du run).
- **Sous-agents** : 5 fabricants + 5 vérificateurs adversariaux + 4 correcteurs (~1,5 M tokens).
- **Findings adversariaux** : 23 (1 critique, 8 majeurs, 14 mineurs) — 19 corrigés, 4 assumés (§4).

## 7. Definition of Done (brief §7)

- [x] Solution .NET 10 compile, `dotnet build` + `dotnet test` verts (140 + 1 réel).
- [x] `docker-compose up` monte l'app + Postgres + MinIO (loopback, healthchecks).
- [x] UI Config : plusieurs clients, cabinets + tokens, S3, déclenchement — parcours §1.5 ;
      isolation vérifiée (tests Data A/B + vérificateur adversarial dédié + correctif du seul
      défaut trouvé).
- [x] UI Monitoring : dashboard par client/cabinet/dossier + alertes trou changelog/échecs.
- [x] Secrets chiffrés en base (AES-256-GCM ; test de lecture SQL brute sans trace du clair ;
      canari de clé au démarrage).
- [x] Backfill réel 100195 → FEC + 13 PDF dans MinIO + `PieceIndex` (sha256) — §1.1.
- [x] Passe changelog v2 → curseur persisté (+ reprise 2ᵉ passe) — §1.1.
- [x] Ce document.
