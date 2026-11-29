using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.RegularExpressions;
using CodexInstanceManager;
using CodexInstanceManager.Workbench;

internal static partial class WorkbenchTests
{
    private static async Task TestUserInputFollowUpAsync(string Root, Action<bool, string> Check)
    {
        string root = Directory.CreateDirectory(Path.Combine(Root, "user-input")).FullName;
        var ProviderList = new[]
        {
            new ReviewProvider(root, eWorkbenchProviderKind.Claude, "claude") { SupportsPermissionMode = true },
            new ReviewProvider(root, eWorkbenchProviderKind.Cursor, "cursor") { SupportsPermissionMode = true },
            new ReviewProvider(root, eWorkbenchProviderKind.Antigravity, "antigravity"),
            new ReviewProvider(root, eWorkbenchProviderKind.Dsh, "dsh"),
        };
        var InstructionProperty = typeof(WorkbenchSendRequest).GetProperty("AgentInstructions", BindingFlags.Instance | BindingFlags.NonPublic)!;
        foreach (var Provider in ProviderList)
            Provider.ReplyText = Request =>
            {
                if (!Request.ClientRequestId.StartsWith("ask", StringComparison.Ordinal)) return "继续执行";
                string tag = Regex.Match((string)InstructionProperty.GetValue(Request)!, "<miedeck-questions token=[a-f0-9]{32}>").Value;
                if (tag.Length == 0) throw new InvalidOperationException("供应商没有收到问答说明");
                if (Request.ClientRequestId == "ask-malformed") return tag + "\n{broken json\n</miedeck-questions>";
                return "先决定处理顺序\n\n" + tag + "\n" +
                    """[{"id":"order","header":"流程","question":"用哪种顺序？","options":[{"label":"分步","description":"逐项确认"}]}]""" +
                    "\n</miedeck-questions>";
            };
        using var Store = new WorkbenchSessionStore(Path.Combine(root, "workbench.sqlite"));
        using var Gateway = new WorkbenchGatewayServer(Store, new WorkbenchLeaseRegistry(), new WorkbenchGitService(),
            new WorkbenchTerminalService(), ProviderList, () => new ManagerSettings());
        var Now = DateTimeOffset.UtcNow;
        Store.SaveWorkspace(new("question-ws", "Fixture", root, false, null, Now, Now));
        await Gateway.StartAsync(CancellationToken.None);
        using var Http = ReviewHttp(Gateway);
        foreach (var Provider in ProviderList)
        {
            string provider = Provider.Kind.ToString().ToLowerInvariant();
            var Created = await SendReviewJsonAsync(Http, HttpMethod.Post, "api/v1/groups",
                new { workspaceId = "question-ws", provider, instanceId = provider }, HttpStatusCode.Created);
            string seatId = Created.GetProperty("seat").GetProperty("id").GetString()!;
            string path = $"api/v1/seats/{seatId}";
            await SendReviewJsonAsync(Http, HttpMethod.Post, path + "/messages", new { clientRequestId = "ask", prompt = "先提问" }, HttpStatusCode.Accepted);
            await WaitReviewCompletedAsync(Store, seatId, "ask");
            var ItemList = Store.ListItems(seatId);
            var Question = ItemList.Single(Item => Item.UserInput is { FollowUp: true });
            Check(Question.Status == eWorkbenchItemStatus.Pending && Question.UserInput!.Questions[0].Options[0].Label == "分步" &&
                ItemList.Single(Item => Item.Kind == eWorkbenchItemKind.AssistantMessage).Text == "先决定处理顺序" &&
                ItemList.Single(Item => Item.Kind == eWorkbenchItemKind.UserMessage).Text == "先提问", provider + " projects a follow-up card without exposing protocol text");
            string inputPath = path + "/user-inputs/" + Uri.EscapeDataString(Question.ItemId);
            await SendReviewJsonAsync(Http, HttpMethod.Post, path + "/messages", new { clientRequestId = "queued", prompt = "Do not overtake question" }, HttpStatusCode.Conflict);
            using (var Accepted = await Http.PostAsJsonAsync(inputPath, new { answers = new { order = "分步" } }))
                Check(Accepted.StatusCode == HttpStatusCode.NoContent, provider + " accepts a structured follow-up answer");
            await WaitReviewCompletedAsync(Store, seatId, "answer:" + Question.ItemId);
            Check(Provider.LastRequest?.Prompt == "对上一轮提问的回答：\n用哪种顺序？\n分步" &&
                Store.ListItems(seatId).Single(Item => Item.ItemId == Question.ItemId).Status == eWorkbenchItemStatus.Completed && Provider.CreateCount == 1,
                provider + " continues the same seat with the answer");
            await SendReviewJsonAsync(Http, HttpMethod.Post, inputPath, new { answers = new { order = "分步" } }, HttpStatusCode.Conflict);
            if (Provider.Kind == eWorkbenchProviderKind.Claude)
            {
                await SendReviewJsonAsync(Http, HttpMethod.Post, path + "/messages", new { clientRequestId = "ask-malformed", prompt = "坏格式" }, HttpStatusCode.Accepted);
                await WaitReviewCompletedAsync(Store, seatId, "ask-malformed");
                Check(Store.ListItems(seatId).Any(Item => Item.Kind == eWorkbenchItemKind.SystemNotice && Item.Text.Contains("提问格式有误")) &&
                    Store.ListItems(seatId).All(Item => Item.UserInput is null || Item.Status != eWorkbenchItemStatus.Pending),
                    "malformed questions show an error and do not block sending");
            }
        }
    }
}
