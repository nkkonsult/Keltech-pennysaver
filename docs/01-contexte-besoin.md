# Contexte & besoin

## Origine

Échange téléphonique avec **Julien Gentile** (cabinet **AVEIA**) le **03/07/2026**
(présents : Samuel LASRY, Nathanaël KLEIN, Yonathan Benhamou côté Keltech/AFID).

Le cabinet a réussi sa **migration vers PennyLane**. Julien exprime une préoccupation :
la **sécurité / disponibilité des données**. Bien que PennyLane soit fiable, ils veulent une
**solution de sauvegarde externe** (FEC + documents) pour parer à une éventuelle indisponibilité
des serveurs PennyLane — contrairement à leur ancienne configuration sur serveurs locaux.

## Périmètre

- **Descendant uniquement** : sauvegarder les données générées sur PennyLane vers un stockage
  maîtrisé. Pas de remontée. L'historique d'avant-migration reste sur l'ancien système **DIA**
  (conservé 10 ans) → **hors périmètre**.
- **Éléments à récupérer** (précisés par Samuel) :
  - **FEC** (fichier texte normé)
  - **Justificatifs** associés aux écritures (factures clients et fournisseurs)
  - **Documents de la GED** (option)
  - **Paramètres entreprise** (si possible)
- **Volumétrie** : le groupe gère **~4000 dossiers** sur PennyLane.
- **Destination** : infrastructure locale sécurisée (NAS) **ou** stockage immuable **S3**.

## Enjeu de fond (argument de vente)

Les CGU API de PennyLane le confirment : à la résiliation, *« you may no longer have access to
any content, data or information submitted to Pennylane »*. La sauvegarde externe indépendante
est donc un vrai gage de **souveraineté** — c'est l'angle produit.

## Acteurs

| Rôle | Qui |
|---|---|
| Client final | Cabinet **AVEIA** — Julien Gentile |
| Prestataire | **Keltech / AFID** |
| Commercial / cadrage | Samuel LASRY |
| Technique / dev | **Nathanaël KLEIN** |
| Sponsor | Yonathan Benhamou |

## Point à clarifier côté client

- **Combien de cabinets (« firms ») compose le « groupe » AVEIA ?** Un token API = un cabinet.
  Si le groupe = N cabinets → N tokens (et N× le débit, cf. `03-poc-resultats.md` §4).
- Où héberge-t-on le S3 : chez Keltech ou au nom du client ? (impacte RGPD / souveraineté).

## Actions issues de l'appel (répartition)

- Rédiger une proposition technique de sauvegarde (FEC + justificatifs) → à transmettre à
  l'informaticien d'AVEIA.
- Tarification basée sur ~4000 dossiers.
- **[Nathanaël] Analyser l'API** pour vérifier récupération des données et volumes → **fait**
  (voir `03-poc-resultats.md`).
- Concevoir le script de synchronisation (différentiel) + le mécanisme de surveillance.
