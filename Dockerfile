# syntax=docker/dockerfile:1
ARG DOTNET_VERSION=11.0

FROM mcr.microsoft.com/dotnet/aspnet:${DOTNET_VERSION}-resolute-chiseled-composite-extra AS base
USER $APP_UID
WORKDIR /app
EXPOSE 8080 8081

FROM mcr.microsoft.com/dotnet/sdk:${DOTNET_VERSION} AS build
WORKDIR /repo
COPY global.json Directory.Build.props .editorconfig ./
COPY src/OrgAI.csproj src/
RUN dotnet restore src/OrgAI.csproj
COPY THIRD-PARTY-NOTICES.txt ./
COPY src/ src/
COPY examples/*.json examples/

FROM build AS publish
RUN dotnet publish src/OrgAI.csproj -c Release --no-restore -p:UseAppHost=false -o /app/publish

FROM base AS runtime
ARG GITHUB_RUN_NUMBER
ENV GITHUB_RUN_NUMBER=$GITHUB_RUN_NUMBER
ENTRYPOINT ["dotnet", "OrgAI.dll"]

# CI supplies the tested publish directory as the build context.
FROM runtime AS prebuilt
COPY . .

FROM runtime AS final
COPY --from=publish /app/publish .
