# Build context: repository root. See the Dockerfile-specific allowlist.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY packages/shared-contracts/ChronicleGate.Contracts.csproj packages/shared-contracts/
COPY packages/persistence/ChronicleGate.Persistence.csproj packages/persistence/
COPY services/identity/ChronicleGate.Identity.csproj services/identity/
COPY services/policy-engine/ChronicleGate.Policy.csproj services/policy-engine/
COPY services/policy-store/ChronicleGate.PolicyStore.csproj services/policy-store/
COPY services/lineage-engine/ChronicleGate.Lineage.csproj services/lineage-engine/
COPY services/event-processor/ChronicleGate.EventProcessor.csproj services/event-processor/
COPY packages/developer-sdk/ChronicleGate.DeveloperSdk.csproj packages/developer-sdk/
COPY services/demo-sessions/ChronicleGate.DemoSessions.csproj services/demo-sessions/
COPY demo/policy-scenarios/ChronicleGate.Demo.PolicyScenarios.csproj demo/policy-scenarios/
COPY packages/outbox/ChronicleGate.Outbox.csproj packages/outbox/
COPY demo/commerce/ChronicleGate.Demo.Commerce.csproj demo/commerce/
COPY services/replay-engine/ChronicleGate.Replay.csproj services/replay-engine/
COPY apps/api-gateway/ChronicleGate.Gateway.csproj apps/api-gateway/
RUN dotnet restore apps/api-gateway/ChronicleGate.Gateway.csproj
COPY packages/shared-contracts/ packages/shared-contracts/
COPY packages/persistence/ packages/persistence/
COPY services/identity/ services/identity/
COPY services/policy-engine/ services/policy-engine/
COPY services/policy-store/ services/policy-store/
COPY services/lineage-engine/ services/lineage-engine/
COPY services/event-processor/ services/event-processor/
COPY packages/developer-sdk/ packages/developer-sdk/
COPY services/demo-sessions/ services/demo-sessions/
COPY demo/policy-scenarios/ demo/policy-scenarios/
COPY packages/outbox/ packages/outbox/
COPY demo/commerce/ demo/commerce/
COPY services/replay-engine/ services/replay-engine/
COPY apps/api-gateway/ apps/api-gateway/
RUN dotnet publish apps/api-gateway/ChronicleGate.Gateway.csproj -c Release --no-restore -o /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
COPY --from=build /app/publish .
USER $APP_UID
ENTRYPOINT ["dotnet", "ChronicleGate.Gateway.dll"]
