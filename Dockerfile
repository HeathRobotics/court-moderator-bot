# Court Moderator API: multi-stage build, runs as the non-root user on port 8080.
FROM node:22-alpine AS web
WORKDIR /web
COPY web/package.json web/package-lock.json ./
RUN npm ci
COPY web/ ./
# the consent drift test reads the C# constant at the same relative path
COPY src/CourtModerator.Api/Auth/ConsentText.cs /src/CourtModerator.Api/Auth/ConsentText.cs
RUN npm test
# vite.config.ts writes to ../src/CourtModerator.Api/wwwroot/app, i.e. /src/... here
RUN npm run build

FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /src
COPY src/CourtModerator.Api/CourtModerator.Api.csproj src/CourtModerator.Api/
RUN dotnet restore src/CourtModerator.Api/CourtModerator.Api.csproj
COPY src/ src/
COPY --from=web /src/CourtModerator.Api/wwwroot/app/ src/CourtModerator.Api/wwwroot/app/
RUN dotnet publish src/CourtModerator.Api/CourtModerator.Api.csproj \
      -c Release -o /app --no-restore /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS runtime
WORKDIR /app
COPY --from=build /app .
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "CourtModerator.Api.dll"]
