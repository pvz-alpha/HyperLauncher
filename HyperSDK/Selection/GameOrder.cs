using HyperSDK.Models;

namespace HyperSDK.Selection;

/// <summary>按已保存的游戏顺序对目录做稳定排序，供界面列表与 MCP 查询共用。</summary>
public static class GameOrder
{
    public static IReadOnlyList<Game> Sort(IReadOnlyList<Game> games, IReadOnlyList<string>? order)
    {
        ArgumentNullException.ThrowIfNull(games);
        if (order is not { Count: > 0 } || games.Count < 2) return games;

        // 历史配置可能包含重复 ID，只保留首次出现的位置。
        var rank = new Dictionary<string, int>(order.Count, StringComparer.Ordinal);
        for (var i = 0; i < order.Count; i++)
        {
            if (order[i] is { Length: > 0 } appCode) rank.TryAdd(appCode, i);
        }

        if (rank.Count == 0) return games;

        // 未出现在已保存顺序中的游戏依靠 OrderBy 的稳定排序维持目录原顺序。
        return [.. games.OrderBy(game => game.AppCode is { } code
            ? rank.GetValueOrDefault(code, int.MaxValue)
            : int.MaxValue)];
    }
}
