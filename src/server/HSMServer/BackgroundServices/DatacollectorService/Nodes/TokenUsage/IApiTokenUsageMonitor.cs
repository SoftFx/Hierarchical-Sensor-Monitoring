using System;

namespace HSMServer.BackgroundServices;

// The add-surface of the API-token usage monitoring (#1402) — the sensors
// registry behind it lives inside DataCollectorWrapper, and the measurement
// middleware consumes it through the gate half below (the only half DI
// publishes), which keeps the middleware unit-testable against a mock
// instead of a booted collector.
//
// A request is attributed to its SLOT (#2246, ADR-0028): the owner's login
// (the grouping segment) and the token's permanent NAME. The name is the
// tree key; the owner id rides along only so the eviction sweep can ask
// whether a live token of that owner still holds the name. Neither the
// TokenId (the authentication lookup key) nor the EntityId crosses this
// surface: the first never does, the second left the tree with the GUID
// paths it produced.
public interface IApiTokenUsageMonitor
{
    void AddRestRequest(string ownerLogin, Guid ownerUserId, string tokenName, double durationMs);

    void AddMcpRequest(string ownerLogin, Guid ownerUserId, string tokenName, double durationMs);

    void AddAuthenticationFailure();
}

// The gate half, split from the add-surface (#1403 review): the raw
// registry (ApiTokenUsageSensors) implements only IApiTokenUsageMonitor —
// it has no gate to expose (it is always on; the gate belongs to whoever
// owns the collector lifecycle). Keeping Enabled off the add-surface
// makes the compiler route every Enabled reader to the adapter
// (MonitoringGate, the live MonitoringOptions value) instead of relying
// on a runtime throw from the registry.
public interface IApiTokenUsageGate : IApiTokenUsageMonitor
{
    // False when self-monitoring is disabled (MonitoringOptions): the
    // middleware skips measurement entirely — no lookups, no sensor
    // registration into a collector that will never publish (#1403).
    bool Enabled { get; }
}
