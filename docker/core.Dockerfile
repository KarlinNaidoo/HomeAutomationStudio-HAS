# Core engine + gateway, with the web UI bundled in.
# Behind a TLS-intercepting proxy, put its CA in a PEM file and set HAS_EXTRA_CA=/path/to/ca.pem.
FROM docker.io/library/node:22-alpine AS ui
WORKDIR /ui
COPY ui/package.json ui/package-lock.json ./
RUN --mount=type=secret,id=extra_ca,required=false \
    if [ -s /run/secrets/extra_ca ]; then export NODE_EXTRA_CA_CERTS=/run/secrets/extra_ca SSL_CERT_FILE=/run/secrets/extra_ca PIP_CERT=/run/secrets/extra_ca; fi; npm ci --no-audit --no-fund
COPY ui/ ./
RUN npm run build

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Directory.Build.props HomeAutomationStudio.slnx ./
COPY src/ src/
RUN --mount=type=secret,id=extra_ca,required=false \
    if [ -s /run/secrets/extra_ca ]; then export NODE_EXTRA_CA_CERTS=/run/secrets/extra_ca SSL_CERT_FILE=/run/secrets/extra_ca PIP_CERT=/run/secrets/extra_ca; fi; dotnet publish src/HomeAutomation.Gateway -c Release -o /out /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /out ./
COPY --from=ui /ui/dist ./wwwroot
ENV ASPNETCORE_URLS=http://0.0.0.0:8080 \
    Gateway__DataPath=/data \
    DOTNET_gcServer=0 \
    DOTNET_TieredPGO=1
VOLUME /data
EXPOSE 8080
HEALTHCHECK --interval=15s --timeout=3s --start-period=10s \
  CMD ["dotnet", "HomeAutomation.Gateway.dll", "--healthcheck"]
ENTRYPOINT ["dotnet", "HomeAutomation.Gateway.dll"]
