# syntax=docker/dockerfile:1

# ==============================================================================
# Web Control Panel (Vue 3 + TypeScript + nginx-unprivileged).
# Build from src/Web:
#   docker build -f src/Web/Dockerfile -t agents-platform/web:local src/Web
# ==============================================================================

FROM node:22-alpine AS build
WORKDIR /app

COPY package.json package-lock.json ./
RUN npm ci

COPY . .
RUN npm run build

FROM nginxinc/nginx-unprivileged:1.27-alpine AS runtime

ENV NGINX_ENVSUBST_FILTER="CONTROL_PLANE_API_URL|NGINX_RESOLVER" \
    NGINX_RESOLVER=10.96.0.10 \
    CONTROL_PLANE_API_URL=http://control-plane.platform-control.svc.cluster.local:8081

COPY nginx.conf.template /etc/nginx/templates/default.conf.template
COPY --from=build /app/dist /usr/share/nginx/html

EXPOSE 8080
