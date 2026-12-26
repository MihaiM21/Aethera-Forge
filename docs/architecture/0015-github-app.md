# ADR 0015: GitHub App integration

- Status: accepted
- Date: 2026-12-24
- Scope: connecting GitHub through an app created from Aethera: the manifest flow, one-repository tokens, one webhook for all repositories

## Context

A private repository needed a token or deploy key per credential, and auto-deploy needed a webhook set up by hand on every repository. Coolify does both with a GitHub App.

## Decision

A GitHub App is one Git credential (`kind = gitHubApp`, github.com only):

- **Creation** uses GitHub's manifest flow: `POST /api/v1/git-credentials/github-app/manifest` returns the form to post to GitHub; GitHub comes back with a one-time code that `POST /api/v1/git-credentials/github-app` exchanges for the app's id, private key and webhook secret. The `state` is encrypted and bound to the organization, the user and one hour, so nobody can make an administrator adopt an app someone else controls. Administrators only, and an API token also needs `secrets:write`. The instance needs a public domain.
- **The private key and webhook secret** are managed secrets and never leave the control plane. An agent receives only an installation token limited to the one repository being cloned, with `contents: read`, valid for an hour. Pull request comments use a token with `pull_requests: write` only. A fork outside the installed account is cloned without any credential.
- **Webhooks**: the app posts every repository's events to `/webhooks/github-app/{credentialId}`, verified with the app's secret. A push or pull request reaches only applications that use this credential and whose repository matches. Each keeps its own webhook row (delivery history, branch filter, on/off switch), created on the first delivery. `installation` events record where the app is installed.
- The UI's content security policy allows posting a form to `https://github.com` (`form-action`).

## Consequences

- Deployments of these applications need api.github.com to be reachable from the control plane.
- Deleting the credential in Aethera does not delete the app on GitHub.
- GitHub Enterprise Server is not supported yet.
