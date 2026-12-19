# Device simulation sandbox: virtual house + devices + its own web UI (port 8070).
# Behind a TLS-intercepting proxy, put its CA in a PEM file and set HAS_EXTRA_CA=/path/to/ca.pem.
FROM docker.io/library/node:22-alpine AS ui
WORKDIR /ui
COPY sandbox-ui/package.json sandbox-ui/package-lock.json ./
RUN --mount=type=secret,id=extra_ca,required=false \
    if [ -s /run/secrets/extra_ca ]; then export NODE_EXTRA_CA_CERTS=/run/secrets/extra_ca; fi; npm ci --no-audit --no-fund
COPY sandbox-ui/ ./
RUN npm run build

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Directory.Build.props ./
COPY src/HomeAutomation.Simulator/ src/HomeAutomation.Simulator/
COPY src/HomeAutomation.Sandbox/ src/HomeAutomation.Sandbox/
RUN --mount=type=secret,id=extra_ca,required=false \
    if [ -s /run/secrets/extra_ca ]; then export SSL_CERT_FILE=/run/secrets/extra_ca; fi; dotnet publish src/HomeAutomation.Sandbox -c Release -o /out /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /out ./
COPY --from=ui /ui/dist ./wwwroot
ENV ASPNETCORE_URLS=http://0.0.0.0:8070 \
    Sandbox__DataPath=/data \
    DOTNET_gcServer=0
# Run as the image's non-root "app" user; /data must be writable by it (a fresh named volume copies this ownership).
RUN mkdir -p /data && chown "$APP_UID":"$APP_UID" /data
USER $APP_UID
VOLUME /data
EXPOSE 8070
HEALTHCHECK --interval=15s --timeout=3s --start-period=10s \
  CMD ["dotnet", "HomeAutomation.Sandbox.dll", "--healthcheck"]
ENTRYPOINT ["dotnet", "HomeAutomation.Sandbox.dll"]
