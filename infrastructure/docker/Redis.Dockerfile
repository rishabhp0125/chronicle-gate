# Preserve Redis 7.4; use the supported Alpine variant and current security packages.
FROM redis:7.4.12-alpine3.22
RUN apk upgrade --no-cache
