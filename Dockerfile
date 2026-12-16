# Court Moderator API: multi-stage build, runs as the non-root user on port 8080.
FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /src
COPY src/CourtModerator.Api/CourtModerator.Api.csproj src/CourtModerator.Api/
RUN dotnet restore src/CourtModerator.Api/CourtModerator.Api.csproj
COPY src/ src/
RUN dotnet publish src/CourtModerator.Api/CourtModerator.Api.csproj \
      -c Release -o /app --no-restore /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS runtime
WORKDIR /app
COPY --from=build /app .
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "CourtModerator.Api.dll"]
