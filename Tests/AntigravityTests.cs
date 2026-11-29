using System.Text.Json;
using CodexInstanceManager;

internal static class AntigravityTests
{
    public static int Run()
    {
        const string RequestId = "owned-request";
        string Workspace(string uri) => AntigravityDesktopClient.Workspace(JsonSerializer.SerializeToElement(
            new { trajectory = new { metadata = new { workspaceUris = new[] { uri } } } }));
        Require(ManagerPaths.Same(Workspace("file:///c%3A/Users/Project%20A/%2520"), @"C:\Users\Project A\%20"), "encoded drive and percent are decoded exactly once");
        Require(ManagerPaths.Same(Workspace("file:///D:/Work"), @"D:\Work"), "ordinary drive URI");
        Require(ManagerPaths.Same(Workspace("file://server/share/Work"), @"\\server\share\Work"), "UNC workspace keeps its server");
        const string idle = "CASCADE_RUN_STATUS_IDLE";
        bool Idle(object snapshot) => AntigravityDesktopClient.IsIdle(JsonSerializer.SerializeToElement(snapshot));
        Require(Idle(new { status = idle }) && Idle(new { status = idle, backgroundTaskCount = 0 }), "idle including older snapshots");
        Require(!Idle(new { status = idle, notFullyIdle = true }) && !Idle(new { status = idle, hasRunningSubagents = true }) &&
            !Idle(new { status = idle, backgroundTaskCount = 1 }) && !Idle(new { status = "CASCADE_RUN_STATUS_RUNNING" }), "all four desktop busy conditions gate notifications");
        var History = JsonSerializer.Deserialize<List<JsonElement>>("""
            [
              {"userInput":{"clientMessageId":"different-request"}},
              {"status":"CORTEX_STEP_STATUS_DONE","plannerResponse":{"response":"old"}},
              {"userInput":{"clientMessageId":"owned-request"}},
              {"status":"CORTEX_STEP_STATUS_DONE","plannerResponse":{"response":"{\"outcome\":\"completed\",\"summary\":\"owned\",\"artifacts\":[]}"}}
            ]
            """)!;
        Require(AntigravityRelayRunner.ReadTurn(RequestId, History.Take(2).ToList(), true, out bool Found) is null && !Found, "old reply must not be attributed to the current request");
        Require(AntigravityRelayRunner.ReadTurn(RequestId, History, false, out Found) is null && Found, "streamed reply must wait for the desktop turn to finish");
        Require(AntigravityRelayRunner.ReadTurn(RequestId, History, true, out Found)?.Summary == "owned" && Found, "completed reply must match the request");
        History.Add(JsonSerializer.SerializeToElement(new { status = "CORTEX_STEP_STATUS_DONE", notifyUser = new
        {
            notificationContent = """核对完成喵～ <mm-report>{"outcome":"completed","summary":"信封","artifacts":[],"review":{"passed":true,"feedback":"通过"}}</mm-report>"""
        } }));
        Require(AntigravityRelayRunner.ReadTurn(RequestId, History, true, out _) is { Summary: "信封", Review.Passed: true }, "native desktop envelope carries its review");

        var Waiting = JsonSerializer.SerializeToElement(new { status = "CORTEX_STEP_STATUS_WAITING" });
        History.Add(Waiting);
        Require(AntigravityRelayRunner.ReadTurn(RequestId, History, true, out _) is null, "outstanding approval must block completion");
        History.RemoveAt(History.Count - 1);
        var NextInput = JsonSerializer.SerializeToElement(new { userInput = new { clientMessageId = "next-request" } });
        History.Add(NextInput);
        Require(AntigravityRelayRunner.ReadTurn(RequestId, History, true, out _)?.Outcome == "needs_decision", "a later user turn must not be used to complete this task");
        var Skill = SkillDistribution.Scan().Single(Target => Target.Agent == "antigravity");
        string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Require(ManagerPaths.Same(Skill.PathValue, Path.Combine(Home, ".gemini", "config", "skills")), "the App must receive skills in its shared global folder");
        Console.WriteLine("PASS Antigravity request attribution, completion gates, and Skill discovery target");
        return 0;
    }

    private static void Require(bool Condition, string Message)
    {
        if (!Condition) throw new InvalidOperationException(Message);
    }
}
