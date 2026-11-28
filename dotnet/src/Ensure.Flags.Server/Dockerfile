# Standalone Ensure Flags service: API + admin UI in one image.
# Build from the repository root:  docker build -f dotnet/src/Ensure.Flags.Server/Dockerfile -t ensure-flags .

FROM node:22-alpine AS ui
WORKDIR /src
COPY package.json package-lock.json ./
RUN npm ci --no-audit --no-fund
COPY angular.json tsconfig.json ./
COPY packages ./packages
RUN npx ng build core && npx ng build flags && npx ng build flags-admin

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS api
WORKDIR /src
COPY dotnet ./dotnet
RUN dotnet publish dotnet/src/Ensure.Flags.Server -c Release -o /app --nologo
COPY --from=ui /src/dotnet/src/Ensure.Flags.Server/wwwroot /app/wwwroot

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=api /app .
ENV ASPNETCORE_HTTP_PORTS=8080 \
    Ensure__Flags__Database__Provider=postgres
EXPOSE 8080
USER app
ENTRYPOINT ["dotnet", "Ensure.Flags.Server.dll"]
