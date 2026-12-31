# Preserve the official runtime and entrypoint; apply current distro security fixes.
FROM rabbitmq:4.3.9-alpine
RUN apk upgrade --no-cache
