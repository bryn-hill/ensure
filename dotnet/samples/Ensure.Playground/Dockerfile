# Ensure playground: all three tools, the playground page and the flags admin UI in one image.
# From the repository root:  docker compose up --build   (or: docker build -f dotnet/samples/Ensure.Playground/Dockerfile .)

FROM node:22-alpine AS ui
WORKDIR /src
COPY package.json package-lock.json ./
RUN npm ci --no-audit --no-fund
COPY angular.json tsconfig.json ./
COPY packages ./packages
COPY samples/playground ./samples/playground
RUN npx ng build core && npx ng build diagnostics && npx ng build flags && npx ng build bug-reporter && npx ng build analytics \
 && npx ng build playground && npx ng build flags-admin --configuration playground

FROM mcr.microsoft.com/dotnet/sdk:8.0 AS api
WORKDIR /src
COPY dotnet ./dotnet
RUN dotnet publish dotnet/samples/Ensure.Playground -c Release -o /app --nologo

FROM mcr.microsoft.com/dotnet/aspnet:8.0
WORKDIR /app
COPY --from=api /app .
COPY --from=ui /src/dist/playground/browser ./spa
COPY --from=ui /src/dist/playground-flags-admin ./flags-admin
RUN mkdir -p /app/App_Data && chown app /app/App_Data
# Development turns on the dev-only behaviour the playground relies on (anonymous flags admin, open persona switching).
ENV ASPNETCORE_HTTP_PORTS=8080 \
    ASPNETCORE_ENVIRONMENT=Development \
    Playground__SelfUrl=http://localhost:8080 \
    Playground__SpaPath=spa \
    Playground__FlagsAdminPath=flags-admin \
    Playground__DataPath=App_Data
EXPOSE 8080
USER app
ENTRYPOINT ["dotnet", "Ensure.Playground.dll"]
