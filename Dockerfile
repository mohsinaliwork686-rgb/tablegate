# tablegate serving MCP over HTTP. For stdio, Claude Desktop and Claude Code run the published DLL
# on your machine instead (see the README).

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY global.json Directory.Build.props Directory.Packages.props .editorconfig ./
COPY src/Tablegate.Core/Tablegate.Core.csproj src/Tablegate.Core/
COPY src/Tablegate.Server/Tablegate.Server.csproj src/Tablegate.Server/
RUN dotnet restore src/Tablegate.Server/Tablegate.Server.csproj
COPY src/ src/
RUN dotnet publish src/Tablegate.Server/Tablegate.Server.csproj --configuration Release --no-restore --output /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app ./
# Listen on 8000 inside the container; compose publishes it on 127.0.0.1 only.
ENV ASPNETCORE_HTTP_PORTS="" \
    Urls=http://0.0.0.0:8000
EXPOSE 8000
USER $APP_UID
ENTRYPOINT ["dotnet", "tablegate.dll"]
CMD ["http"]
