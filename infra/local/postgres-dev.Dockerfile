# LOCAL AND CI ONLY. The database of docker-compose.yml, docker-compose.poc.yml and docker-compose.poc-prod.yml, so
# also of every CI job that starts Postgres. Never deployed: the hosted trial uses Azure's managed Postgres 16
# (infra/main.bicep).
#
# The upstream image with two changes (checked 2026-11-28 with Trivy 0.69.3, the version CI runs):
#  1. `apk upgrade`. postgres:16.15-alpine was built on 2026-11-05 and not rebuilt since. Its krb5-libs, libxml2 and
#     libxslt packages had 26 HIGH findings that Alpine has already fixed; this installs the fixed packages.
#  2. It starts as the postgres user, and gosu is removed. Upstream starts as root, and its entrypoint calls gosu once,
#     only when it is root, to switch to postgres. That gosu (1.19, built with go1.24.6) had 26 HIGH Go standard
#     library findings. Started as postgres, the entrypoint never calls it. A new named volume takes the owner of the
#     image's data directory (postgres), and a dev volume the upstream image created is already owned by postgres.
# CI's image-scan job builds this image with docker compose and gates on it with no ignore list.
#
# postgres:16.15-alpine resolved 2026-11-28 to this multi-arch index digest. Stay on 16, the version Azure runs.
FROM postgres:16.15-alpine@sha256:aa6cb33cf4c19c765cefcf48d96176258800870a9a1e930ad126200f9d825139
RUN apk upgrade --no-cache && rm /usr/local/bin/gosu
USER postgres
