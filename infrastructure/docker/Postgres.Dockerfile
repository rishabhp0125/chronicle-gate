# Local Compose only; the public preview uses its separately configured PostgreSQL.
# Retain the upstream Alpine 3.25 entrypoint and replace its one gosu exec with
# the distro-maintained su-exec privilege-drop utility (not a root bypass).
FROM postgres:17.12-alpine3.25
RUN set -eux; \
    apk upgrade --no-cache; \
    apk add --no-cache su-exec; \
    test -x /sbin/su-exec; \
    test -x /usr/local/bin/gosu; \
    test "$(grep -cF 'exec gosu postgres "$BASH_SOURCE" "$@"' /usr/local/bin/docker-entrypoint.sh)" = 1; \
    sed -i 's@exec gosu postgres @exec /sbin/su-exec postgres @' /usr/local/bin/docker-entrypoint.sh; \
    if grep -E '^[[:space:]]*exec gosu[[:space:]]' /usr/local/bin/docker-entrypoint.sh; then exit 1; fi; \
    rm /usr/local/bin/gosu; \
    /sbin/su-exec postgres sh -ec 'test "$(id -u)" = "$(id -u postgres)"; test "$(id -g)" = "$(id -g postgres)"; test "$(id -u)" != 0'
