FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Directory.Build.props ./
COPY src/HomeAutomation.Simulator/ src/HomeAutomation.Simulator/
COPY src/HomeAutomation.Simulator.Cli/ src/HomeAutomation.Simulator.Cli/
RUN --mount=type=secret,id=extra_ca,required=false \
    if [ -s /run/secrets/extra_ca ]; then export NODE_EXTRA_CA_CERTS=/run/secrets/extra_ca SSL_CERT_FILE=/run/secrets/extra_ca PIP_CERT=/run/secrets/extra_ca; fi; dotnet publish src/HomeAutomation.Simulator.Cli -c Release -o /out /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/runtime:10.0
WORKDIR /app
COPY --from=build /out ./
ENTRYPOINT ["dotnet", "HomeAutomation.Simulator.Cli.dll"]
