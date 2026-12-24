FROM --platform=$BUILDPLATFORM node:22-alpine AS client
WORKDIR /srv
COPY package.json package-lock.json ./
RUN npm ci --ignore-scripts --no-audit --no-fund
COPY client/ client/
RUN npm run build:client

FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0.405 AS build
WORKDIR /srv
COPY global.json Directory.Build.props ./
COPY src/TraceCase.Core/TraceCase.Core.csproj src/TraceCase.Core/
COPY src/TraceCase.Api/TraceCase.Api.csproj src/TraceCase.Api/
RUN dotnet restore src/TraceCase.Api
COPY src/ src/
COPY --from=client /srv/src/TraceCase.Api/wwwroot/assets/ src/TraceCase.Api/wwwroot/assets/
# The contract is written and checked by the normal build, not here.
RUN dotnet publish src/TraceCase.Api --no-restore -c Release -o /out -p:UseAppHost=false -p:OpenApiGenerateDocuments=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /srv
ENV DOTNET_EnableDiagnostics=0
COPY --from=build /out ./
USER $APP_UID
ENTRYPOINT ["dotnet", "TraceCase.Api.dll"]
