# Build context: services/assistant-service
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY src/ src/
# Policy documents are embedded into the Application assembly at build time.
COPY knowledge/ knowledge/
RUN dotnet publish src/SmartParking.Assistant.Api/SmartParking.Assistant.Api.csproj -c Release -o /app/publish

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app/publish .
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080
USER app
ENTRYPOINT ["dotnet", "SmartParking.Assistant.Api.dll"]
