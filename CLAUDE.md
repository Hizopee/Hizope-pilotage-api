# Hizope-pilotage-api
API de pilotage interne Hizope (tableau de bord Stripe, frais/marge nette, modération Gaia). .NET 10, Docker.

## Commandes
- `dotnet build HizopePilotage.slnx` · `dotnet test HizopePilotage.slnx` (tests/HizopePilotage.Api.Tests)
- Lancer : `dotnet run --project src/HizopePilotage.Api`

## Conventions
- Accès à des clés Stripe et à des données Gaia (modération) : sécurité critique, audit avant prod.
- CI/CD : `deploy.yml` (build + tests sur PR, déploiement sur `main`, image ghcr.io/hizopee/hizope-pilotage-api).

## Git
- Branche `main` = production (déploiement auto). Travail en branche `feat/…` / `fix/…` puis PR vers `main`, fusionnée par la session architecte ; promotion en prod seulement après audit-securite + accord de Joyce.
- Commits et PR en français, courts. Une PR = une tâche.
- Ne jamais lire ni committer de secret (`.env*`, clés, mots de passe).
