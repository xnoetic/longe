namespace Longe.Expedition.Definitions;

/// <summary>
/// 所有远征及委托只读服务端点声明的形参白名单表，由 <c>Longe.Web.Client.RemoteEndpointParameters</c> 合并校验 exact-args。
/// </summary>
public static class ExpeditionRemoteParameters
{
    /// <summary>远征与委托全部一元 RPC 端点的精确允许形参名集合。</summary>
    public static IReadOnlyDictionary<string, string[]> All { get; } =
        new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["expedition/logbook/query"] = ["volume", "filter", "cursor"],
            ["expedition/logbook/rebuild"] = [],
            ["expedition/logbook/monthly"] = ["months", "includeArchived"],
            ["expedition/logbook/cross"] = ["classIds", "weaponKeys", "effortIds"],
            ["expedition/medals/get"] = [],
            ["expedition/medals/record"] = ["source", "sessionId", "at"],
            ["expedition/verdict/get"] = ["sessionId"],
            ["expedition/verdict/list"] = [],
            ["expedition/verdict/put"] = ["sessionId", "verdict", "note", "expectedRevision"],
            ["expedition/away/get"] = [],
            ["expedition/away/ack"] = ["sessionId", "seq"],
            ["expedition/layout/get"] = ["mode"],
            ["expedition/layout/put"] = ["mode", "layout", "expectedRevision", "updatedBy"],
            ["expedition/player/get"] = ["key"],
            ["expedition/player/put"] = ["key", "preferences", "expectedRevision"],
            ["expedition/blueprint/list"] = [],
            ["expedition/blueprint/get"] = ["id"],
            ["expedition/blueprint/validate"] = ["blueprint"],
            ["expedition/blueprint/templates"] = [],
            ["expedition/blueprint/proposals"] = [],
            ["expedition/blueprint/accept"] = ["requestId"],
            ["expedition/blueprint/reject"] = ["requestId"],
            ["expedition/blueprint/retire"] = ["id"],
            ["expedition/sensor/list"] = [],
            ["expedition/sensor/get"] = ["id"],
            ["expedition/sensor/put"] = ["recipe", "expectedRevision"],
            ["expedition/sensor/delete"] = ["id"],
            ["expedition/sensor/presets"] = [],
            ["expedition/sensor/readings"] = ["recipeId", "limit"],
            ["expedition/sensor/run-now"] = ["id"],
            ["routines/list"] = ["sessionId"],
            ["routines/history"] = ["sessionId", "routineId", "limit"],
        };
}
