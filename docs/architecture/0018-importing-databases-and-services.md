# ADR 0018: Importing databases and services

- Status: accepted
- Date: 2026-12-27
- Scope: what the Coolify import creates for databases, one-click services, volumes and scheduled tasks, and the host names imported workloads keep
- Related: [ADR 0008](0008-product-ui.md) (service templates), [ADR 0010](0010-backups-notifications-tasks.md) (scheduled tasks, compose), [ADR 0017](0017-side-by-side-with-another-proxy.md)

## Context

The first version of the import created applications only. Databases had to be made from a template, with new credentials and a new name, and
every connection string changed by hand. That is the slowest and most error-prone part of a migration, and it rules out moving one
application at a time: an application that moved would need other settings than one that has not.

## Decision

**A database becomes a service of the matching template, with its own image and credentials.** The image is taken literally
(`postgres:17-alpine`, not the template's `postgres:17`): the data directory was written by it, and another build of the same version can
sort text differently and damage indexes. The template's generated password is not used. An engine without a template is listed and skipped.

**A one-click service becomes a compose application** with Coolify's compose file, minus what only means something to Coolify: routing labels,
`container_name`, `exclude_from_hc`, files written from the YAML. Volumes and networks that its templates leave undeclared are declared,
because Docker Compose refuses them otherwise. It then passes the same checks as any compose file. The container port of a
domain comes from the address or from Coolify's `SERVICE_URL_<NAME>_<PORT>` variable.

**Imported workloads keep their former host name.** `workloads.imported_id` holds the identifier in Coolify. The deployment adds it as a DNS
alias in the environment's network: `<id>` for a single container, `<service>-<id>` for each service of a compose project, as Coolify names
its containers. A preview does not get the alias.

**Nothing takes effect by itself.**

- Volumes are created empty. Moving data is a separate step.
- Scheduled tasks arrive switched off. Coolify still runs its own.
- Host ports are left out unless asked for. Databases are never published, even when Coolify opened them to the internet.
- What was imported is recognised by its identifier and not imported again.

**Secrets.** The compose file and the passwords need a token with `read:sensitive`. The preview never returns a value. A resource whose
password or compose file is missing is skipped with that reason, not created half-finished.

## Consequences

- Connection strings that came along keep working, before and after the database itself moves.
- For the same reason two databases can answer to one name: an imported one that was deployed, and the Coolify container if it is attached to
  the environment's network. The import says not to deploy a database before its data is moved, and the step that moves it has to detach the
  old one first.
- A compose file in a repository is not changed, so the host ports it publishes are. Such an application cannot be deployed next to its
  Coolify copy yet.
- Storages and scheduled tasks come from newer parts of Coolify's API. An older version answers 404; the usual data path of the engine is
  used then, and there are no tasks.
