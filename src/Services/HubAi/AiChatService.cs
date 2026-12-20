using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ClassSoftwareHub.Desktop.Core;
using ClassSoftwareHub.Desktop.Services.Diagnostics;

namespace ClassSoftwareHub.Desktop.Services.HubAi;

/// <summary>
/// 一轮对话的编排：组装 system prompt、跑 Agent 循环、把工具结果回灌。
///
/// <para>
/// 循环就是「Agent」和「聊天」的全部差别：模型说要调工具 → 宿主执行 → 结果塞回 messages → 再问一次。
/// </para>
/// <para>
/// ⛔ **不限制轮次**，改为限时长（<c>AnswerBudget</c>，8 分钟）。
/// 按「最多 5 次工具往返」限轮次会把正常的深链路截断。
/// </para>
/// <para>
/// ⛔ 本类不碰任何 UI，也不碰网络细节。UI 只通过三个回调观察：增量文本、状态提示、换气泡。
/// </para>
/// </summary>
public sealed class AiChatService
{
    /// <summary>
    /// 一轮问答（含全部工具往返）的时长上限：8 分钟。
    ///
    /// <para>
    /// 为什么按时长而不按轮次：轮次和真实耗时不成比例 —— 查一遍 AppData 体积要几十秒，
    /// 检索软件库只要几百毫秒，同样是"第 5 轮"，一个还在关键路径上、一个早该结束。
    /// 用户能感知的是"等了多久"，所以就按这个卡。
    /// </para>
    /// <para>
    /// ⚠️ 它有**两个作用**：① 每轮开始前检查，到点就带着已查到的部分收尾；
    /// ② 挂在 <see cref="CancellationTokenSource"/> 上，单次请求卡死时也能掐掉 ——
    /// 否则第一条流就能把界面上挂半小时，等不到下一轮检查。
    /// </para>
    /// <para>
    /// 判定逻辑本身在 <see cref="AiTimeBudget"/>（纯函数）。
    /// </para>
    /// <para>
    /// 🅳 调试用：设环境变量 <c>CSH_AI_BUDGET_SECONDS=25</c> 启动，就把预算临时改成 25 秒 ——
    /// 否则"到点会怎样"只能真等 8 分钟才知道。只在 Debug 版生效，正式版恒为 8 分钟。
    /// </para>
    /// </summary>
#if DEBUG
    private static readonly TimeSpan AnswerBudget = ResolveBudget();

    private static TimeSpan ResolveBudget()
    {
        var raw = Environment.GetEnvironmentVariable("CSH_AI_BUDGET_SECONDS");
        if (int.TryParse(raw, out var seconds) && seconds > 0)
        {
            AppLog.Warn("hubai", $"问答预算｜来源=环境变量 CSH_AI_BUDGET_SECONDS｜预算={seconds}s");
            return TimeSpan.FromSeconds(seconds);
        }

        return AiTimeBudget.Default;
    }
#else
    private static readonly TimeSpan AnswerBudget = AiTimeBudget.Default;
#endif

    /// <summary>历史消息上限（含 system）。超了就丢最早的对话，保住 system prompt。</summary>
    private const int MaxHistoryMessages = 20;

    private readonly List<AiMessage> _messages = new();

    /// <summary>
    /// 被裁掉、但**还没压成摘要**的那些轮次。
    /// 攒够一定量才真正调模型压缩 —— 每轮都压一次不划算，而摘要本身也要花钱。
    /// </summary>
    private readonly List<AiMessage> _pendingDrop = new();

    /// <summary>已经压出来的历史要点（会拼进 system 提示）。</summary>
    private string? _historySummary;

    /// <summary>不含摘要的原始 system 提示 —— 每次重拼摘要都从它起算，避免摘要层层叠加。</summary>
    private string? _baseSystemPrompt;

    /// <summary>当前 system 提示用的助手模板（设置页「助手模板」）。模板变了才重建 system 提示。</summary>
    private string? _promptTemplateId;

    /// <summary>攒到多少字符才开始压缩。太小会"每轮都调一次模型"，太大等于没压。</summary>
    private const int SummarizeTriggerChars = 3000;

    /// <summary>送去压缩的原文上限（再长就截断，压不动也没有意义）。</summary>
    private const int SummarizeInputChars = 8000;

    private const string SummaryHeader = "【早前对话摘要】";

    /// <summary>
    /// 页面现场数据在 system 提示里的包裹标记。
    /// <para>
    /// 每轮都换一份新的，所以要靠标记把**上一轮那块**精确摘掉再贴新的 ——
    /// 否则会一层层叠上去，几轮之后 system 里堆满过期的清单。
    /// </para>
    /// </summary>
    private const string ContextOpen =
        "\n\n===== 当前页面的现场数据（程序按界面现状生成，回答涉及这些数字与清单时以此为准；" +
        "不要整段复述给用户，也不要再让用户自己去翻）=====\n";

    private const string ContextClose = "\n===== 现场数据结束 =====";

    // 移植：上游用 C# 11 的原始字符串，net6 + LangVersion 10 不支持 ⇒ 改普通字符串拼接。
    private const string SummaryPrompt =
        "你是对话压缩器。把下面这段更早的对话压成不超过 200 字的要点，供后续继续对话使用。\n\n" +
        "必须保留：用户的真实目标、已经确认的结论、用户给出的硬性约束、还没做完的事。\n" +
        "不要保留：寒暄、重复的追问、工具返回的原始清单、已经作废的中间推理。\n" +
        "只输出要点本身，不要开场白、不要评论、不要分点标题。";

    /// <summary>本轮的工具上下文：命中过的软件、调用轨迹。UI 从这儿取推荐卡。</summary>
    public ToolSession Session { get; } = new();

    public void Reset()
    {
        _messages.Clear();
        _pendingDrop.Clear();
        _historySummary = null;
        _baseSystemPrompt = null;
        Session.Reset();
    }

    /// <summary>当前消息快照，用于存档。</summary>
    public IReadOnlyList<AiMessage> Snapshot() => _messages.ToList();

    /// <summary>
    /// 恢复一段历史继续聊。
    /// ⚠️ **跳过 system**：体检单是"当时的机器状态"，隔天再看已经不准；
    ///    留着旧 system 会让模型对着过期数据说话，不如让下次提问时按当前状态重新生成。
    /// </summary>
    public void Restore(IEnumerable<AiMessage> messages)
    {
        _messages.Clear();
        // 换了一支/换了一段，之前那份摘要就不再代表当前上下文
        _pendingDrop.Clear();
        _historySummary = null;
        _baseSystemPrompt = null;
        Session.Reset();

        foreach (var message in messages)
        {
            if (message.Role == "system") continue;

            // ⛔⛔ assistant 的 content 不能为空。存档里允许存「只有思考、没有正文」的那一轮（工具调用中间态），
            //    但把它原样塞回上下文，下一轮请求会被服务端判成 400：
            //    `Invalid assistant message: content or tool_calls must be set`。
            //    这种消息对后续对话也没有价值，直接丢掉。
            if (message.Role == "assistant" && string.IsNullOrWhiteSpace(message.Content)) continue;

            // ⛔⛔ **`tool` 角色的消息必须在恢复时丢掉**。
            //    协议要求：`role=tool` 只能作为「上一条 assistant 的 tool_calls」的应答出现。
            //    而上面那行恰好把「带 tool_calls、但正文为空」的那一轮 assistant 丢了 ——
            //    它后面的 tool 消息就失去了配对，服务端直接 400：
            //    `Messages with role 'tool' must be a response to a preceding message with 'tool_calls'`。
            //    tool 结果只是中间态，对后续对话没有价值，一并丢掉最稳妥。
            if (message.Role == "tool") continue;

            _messages.Add(message);
        }
    }

    /// <summary>
    /// 跑一轮完整问答。<paramref name="onDelta"/> 会在**每一轮**模型输出时被调用，
    /// 所以第一次工具调用之后要换气泡 —— 否则"我先看看磁盘"和最终回答会糊成一段。
    /// </summary>
    /// <returns>本轮所有请求的**累计用量**（含工具往返产生的每一轮）。</returns>
    /// <param name="appendUserMessage">
    /// 是否把 <paramref name="userText"/> 作为一条新的 user 消息追加进上下文。
    /// <para>
    /// ⚠️ 「重新生成」时提问已经在上下文里了，只需要模型再答一次 ——
    /// 这时传 false，否则同一句话会在上下文里出现两遍（模型会以为自己被追问）。
    /// </para>
    /// </param>
    /// <param name="approveTool">
    /// 需要人工确认的工具（会改动系统的那些）执行前的闸门：返回 false 表示用户拒绝。
    /// 当前工具全部只读，所以这个回调暂时不会被调用 —— 但通道留着，加写类工具时不用再改这里。
    /// </param>
    /// <param name="pageContext">
    /// 用户此刻所在页面的现场数据（JSON，见 <see cref="Core.PageContextDoc"/>）。
    /// <para>
    /// ⚠️ 走 system 通道，**不进用户消息**：塞进 <paramref name="userText"/> 的话，
    /// 用户气泡和历史列表里会混入机器文本。
    /// 传 null = 摘掉上一轮那块，别让旧页面的清单留在上下文里。
    /// </para>
    /// </param>
    public async Task<AiUsage> RunAsync(
        AiConfig cfg,
        MachineSnapshot snapshot,
        IReadOnlyList<ToolDefinition> tools,
        string userText,
        Action<string>? onDelta,
        Action<string>? onStatus,
        Action? onNewBubble,
        CancellationToken ct,
        Action<string>? onReasoning = null,
        Action<string>? onToolDone = null,
        bool appendUserMessage = true,
        Func<string, string, Task<bool>>? approveTool = null,
        string? pageContext = null)
    {
        Session.Reset();
        // ⚠️ 必须把 tools 传下去：没有工具时提示词里**绝不能**提"可以调用工具" ——
        //    否则模型会自己编 `<tool_call>{...}</tool_call>` 的文本吐给用户。
        EnsureSystemPrompt(snapshot, tools);

        if (appendUserMessage) _messages.Add(AiMessage.User(userText));
        TrimHistory(cfg.ContextLimit);
        await SummarizeIfNeededAsync(cfg, ct);

        // ⚠️ 必须排在压缩之后：压缩会拿 `_baseSystemPrompt` 重拼整条 system，先贴的会被冲掉
        ApplyPageContext(pageContext);

        var total = AiUsage.Empty;

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var stopReason = AiStopReason.None;

        // 预算到点要能掐断正在跑的那条流，所以挂一个带截止的令牌；
        // 用户点「停止」走的是 ct，两者在这里合并 —— 下面的 catch 靠 ct 区分是谁按的停。
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(AnswerBudget);

        try
        {
            for (var round = 0; ; round++)
            {
                stopReason = AiTimeBudget.CheckBeforeRound(watch.Elapsed, round, AnswerBudget, AiTimeBudget.RoundGuard);
                if (stopReason != AiStopReason.None) break;

                var turn = await AiClient.StreamTurnAsync(cfg, _messages, tools, onDelta, onReasoning, deadline.Token);
                total = total.Plus(turn.Usage);

                if (!turn.WantsTools)
                {
                    if (turn.Content.Length > 0)
                    {
                        _messages.Add(new AiMessage("assistant", turn.Content) { Reasoning = turn.Reasoning });
                    }
                    return total;
                }

                // 把模型的"我要调工具"记进历史，否则下一轮的上下文对不上。
                // ⚠️ Reasoning 必须一起带上：DeepSeek / Kimi / GLM 在带 tools 时会校验它。
                _messages.Add(new AiMessage("assistant", turn.Content)
                {
                    ToolCalls = turn.ToolCalls,
                    Reasoning = turn.Reasoning,
                });

                foreach (var call in turn.ToolCalls)
                {
                    // 工具也吃预算的令牌：预算到点立刻收手，不要让一个 90 秒的工具再把时间拖出去
                    deadline.Token.ThrowIfCancellationRequested();

                    // ⛔ 会改动系统的工具必须先问人。当前全部只读，不会走到这儿。
                    if (ToolRunner.RequiresApproval(call.Name) && approveTool is not null)
                    {
                        onStatus?.Invoke($"等待确认：{call.Name}");
                        AppLog.Step("hubai", $"工具授权｜工具={call.Name}｜状态=等待用户确认");

                        var approved = await approveTool(call.Name, call.Arguments);

                        if (!approved)
                        {
                            AppLog.Step("hubai", $"工具授权｜工具={call.Name}｜结果=用户拒绝｜处置=不执行并如实告知");
                            _messages.Add(AiMessage.Tool(call.Id,
                                "用户拒绝了这次操作。不要重试同一动作，如实说明，并给出不需要改动系统的替代方案。"));
                            onToolDone?.Invoke("已拒绝这次操作");
                            continue;
                        }
                    }

                    onStatus?.Invoke(DescribeTool(call.Name));
                    AppLog.Step("hubai", $"工具调用开始｜工具={call.Name}｜轮次={round + 1}｜已用={watch.Elapsed.TotalSeconds:0}s");

                    // ⚠️ 传的是 deadline.Token，不是 ct：预算到点时 ToolRunner 会原样往外抛
                    //    （它只把"自己的 90 秒超时"翻成结果字符串），正好落到下面的 catch 里
                    var result = await ToolRunner.ExecuteAsync(call.Name, call.Arguments, Session, deadline.Token);
                    _messages.Add(AiMessage.Tool(call.Id, result));

                    // 界面上留一条"已读取 xxx"的痕迹 —— 否则工具调用前后两段回答之间完全是空的，
                    // 看起来像对话断掉了。
                    onToolDone?.Invoke(DescribeToolDone(call.Name));
                }

                onNewBubble?.Invoke();
            }
        }
        catch (OperationCanceledException)
        {
            // ⚠️ 这里**不能**只写 "catch when (!ct.IsCancellationRequested)"：
            //    单次请求的 HTTP 超时（120 秒）抛的是 TaskCanceledException，用户令牌并没有被取消，
            //    那样会把它当成"8 分钟预算用尽"—— 明明只跑了 2 分钟，却告诉用户跑到上限（第一次就这么写错了）。
            //    所以一律接住，再靠 AiTimeBudget 按"用户有没有按停止 + 已耗时"分类。
            stopReason = AiTimeBudget.ClassifyCancel(ct.IsCancellationRequested, watch.Elapsed, AnswerBudget, AiTimeBudget.Slack);

            // ⛔ 无论谁按的停，都要收拾**半截的工具配对**：模型这一轮可能一次点了两个工具，
            //    第一个跑完、第二个没跑就中断了 —— 少一条 tool 应答，下一次请求会被服务端 400 打回
            //    （这个坑本来就有，用户点停止后再提问就撞，只是以前没人把它和"停止"联系起来）。
            var repaired = HistoryRepair.Close(_messages);
            if (repaired > 0)
                AppLog.Warn("hubai", $"历史修复｜动作=补齐未回应的工具结果｜条数={repaired}｜原因=上一轮未正常收尾｜不补齐则下次请求被服务端拒绝");

            // 用户自己按的停止：保持原样往上抛，让上层静默保留已生成的部分（既有行为，别改）
            if (stopReason == AiStopReason.None) throw;
        }

        if (stopReason == AiStopReason.None) return total;

        var used = watch.Elapsed;
        AppLog.Warn("hubai",
            $"本轮问答中止｜原因={stopReason}｜已用={used.TotalSeconds:0}s｜预算={AnswerBudget.TotalSeconds:0}s" +
            $"｜上下文={_messages.Count} 条｜累计 token={total.TotalTokens}");

        // 说明也要进上下文：不然用户追问"刚才怎么停了"时，模型不知道自己被打断过，会把已经做过的事重做一遍
        var notice = AiTimeBudget.Describe(stopReason, AnswerBudget).TrimStart('\r', '\n');
        onDelta?.Invoke(AiTimeBudget.Describe(stopReason, AnswerBudget));
        _messages.Add(new AiMessage("assistant", notice));

        return total;
    }

    // ══════════════════════════════════════════════════════
    //  上下文压缩
    // ══════════════════════════════════════════════════════

    /// <summary>
    /// 把这段时间裁掉的历史压成一段要点，拼进 system 提示。
    ///
    /// <para>
    /// ⛔ 只在**攒够量**时才真调模型：本方法每轮请求前都会跑，若每次都压，
    ///    每轮就多一次往返（时间和钱都翻倍），摘要也会退化成流水账。
    /// </para>
    /// <para>
    /// ⚠️ 失败不影响对话：压不出来就算了，这些轮次本来就已经被裁掉（等于回到旧的纯截断行为）。
    /// </para>
    /// </summary>
    private async Task SummarizeIfNeededAsync(AiConfig cfg, CancellationToken ct)
    {
        if (_pendingDrop.Count == 0) return;
        if (_pendingDrop.Sum(TokenChars) < SummarizeTriggerChars) return;

        var material = new StringBuilder();

        if (!string.IsNullOrWhiteSpace(_historySummary))
            material.AppendLine("（更早的对话已经压过一次，要点如下）").AppendLine(_historySummary).AppendLine();

        foreach (var message in _pendingDrop)
        {
            if (string.IsNullOrWhiteSpace(message.Content)) continue;
            material.AppendLine(message.Role == "user" ? $"用户：{message.Content}" : $"助手：{message.Content}");
        }

        if (material.Length == 0)
        {
            _pendingDrop.Clear();
            return;
        }

        var input = material.ToString();
        if (input.Length > SummarizeInputChars) input = input[..SummarizeInputChars];

        var count = _pendingDrop.Count;
        var chars = _pendingDrop.Sum(TokenChars);

        try
        {
            // 摘要不需要深度思考：关掉能省一大截 token，也避免"只想不说"根本压不出东西
            var cheap = cfg with { Thinking = false, Effort = "low" };

            var request = new List<AiMessage>
            {
                AiMessage.System(SummaryPrompt),
                AiMessage.User(input),
            };

            var sb = new StringBuilder();
            await AiClient.StreamTurnAsync(cheap, request, null, chunk => sb.Append(chunk), null, ct);

            var summary = sb.ToString().Trim();
            if (summary.Length == 0)
            {
                AppLog.Warn("hubai", $"上下文摘要｜结果=空｜待压条数={_pendingDrop.Count}｜处置=退回纯截断");
                _pendingDrop.Clear();
                return;
            }

            _historySummary = summary;
            ApplySummary(summary);
            AppLog.Step("hubai", $"上下文摘要完成｜压缩条数={count}｜原文={chars} 字｜摘要={summary.Length} 字");
            _pendingDrop.Clear();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLog.Exception("hubai", ex, $"生成上下文摘要｜待压条数={_pendingDrop.Count}");
            _pendingDrop.Clear();      // 别每轮重试同一批，直接退回纯截断
        }
    }

    /// <summary>
    /// 把摘要拼到系统提示后面。
    /// ⚠️ 每次都从**原始提示**重拼，否则摘要会一层套一层，上下文反而越压越大。
    /// </summary>
    private void ApplySummary(string summary)
    {
        if (_messages.Count == 0 || _messages[0].Role != "system") return;

        var basePrompt = _baseSystemPrompt ?? _messages[0].Content;
        _messages[0] = new AiMessage("system", $"{basePrompt}\n\n{SummaryHeader}\n{summary}");
    }

    // ══════════════════════════════════════════════════════
    //  页面现场数据
    // ══════════════════════════════════════════════════════

    /// <summary>
    /// 把这一页的现场数据贴到 system 提示末尾（旧的那块先摘掉）。
    /// <para>
    /// 语义：模型回答"哪个目录占地方""装了哪些软件"这类问题时，直接引用这里的数字，
    /// 不必再让用户自己去看界面，也不必再调工具扫一遍。
    /// </para>
    /// </summary>
    private void ApplyPageContext(string? json)
    {
        if (_messages.Count == 0 || _messages[0].Role != "system") return;

        var content = StripPageContext(_messages[0].Content);
        if (!string.IsNullOrWhiteSpace(json))
            content = content + ContextOpen + json + ContextClose;

        if (!string.Equals(content, _messages[0].Content, StringComparison.Ordinal))
            _messages[0] = new AiMessage("system", content);
    }

    /// <summary>摘掉上一次贴进去的现场数据（没有就原样返回）。</summary>
    private static string StripPageContext(string content)
    {
        var start = content.IndexOf(ContextOpen, StringComparison.Ordinal);
        if (start < 0) return content;

        var close = content.IndexOf(ContextClose, StringComparison.Ordinal);
        return close < 0
            ? content[..start]
            : content[..start] + content[(close + ContextClose.Length)..];
    }

    // ══════════════════════════════════════════════════════
    //  提示词
    // ══════════════════════════════════════════════════════

    private void EnsureSystemPrompt(MachineSnapshot snapshot, IReadOnlyList<ToolDefinition>? tools = null)
    {
        // 助手模板（自上游 dv1.2.4 移植）：设置页切换后，已存在的会话也要换到新预设 ——
        // 记下当前模板，不一致就把旧 system 摘掉重建（历史正文不受影响）。
        var templateId = App.Settings.Current.HubAiTemplate;

        if (_messages.Count > 0 && _messages[0].Role == "system")
        {
            if (string.Equals(_promptTemplateId, templateId, StringComparison.Ordinal)) return;
            _messages.RemoveAt(0);
            AppLog.Info("hubai", $"助手模板已切换为 {templateId}，重建系统提示");
        }

        var hasTools = tools is { Count: > 0 };

        // 需求 27 的按钮工具：提示词里必须**确有其事**才提它（联网开着但总闸关着时它不在清单里）
        var hasActions = tools?.Any(t => t.Id == "suggest_actions") == true;

        // 摘要要拼在**原始提示**之后，所以先把原始提示记下来（见 ApplySummary）
        var prompt = BuildSystemPrompt(MachineDigest.ToPrompt(snapshot), App.Settings.Current.UserDisplayName,
                                       hasTools, hasActions, templateId);
        _baseSystemPrompt = prompt;
        _promptTemplateId = templateId;

        _messages.Insert(0, AiMessage.System(prompt));
    }

    /// <summary>
    /// 系统提示。
    ///
    /// <para>
    /// ⛔⛔ 历史教训：最初这版把模型写死成"电脑顾问"——
    /// 只依据本机数据、只谈瓶颈、300 字以内、结论先行。结果用户问"什么是猴子"直接被拒，
    /// 回答也变得干瘪、不敢展开。
    /// <b>API 是用户自己付钱，宿主没有任何理由限制它能聊什么。</b>
    /// </para>
    /// <para>
    /// 现在的边界只有三条，而且都是**产品上必须的**：
    /// <list type="number">
    ///   <item>不能修改电脑（只读）—— 这是安全承诺，写进了界面的红条；</item>
    ///   <item>涉及本机状态必须先调工具，不许编造机器数据 —— 编出来的"你有 8GB 内存"会误导人；</item>
    ///   <item>推荐软件只能从站内软件库检索结果里选 —— 否则会给出一堆本站下载不到的软件。</item>
    /// </list>
    /// 除此之外：**什么问题都可以答，想答多细就答多细**。
    /// </para>
    /// <para>
    /// ⚠️ 2026-11-01（需求 27）：模型还能调 <c>suggest_actions</c> 在回答末尾放按钮。
    /// 这不破坏上面第一条 —— 按钮是给**用户**点的，点了才算用户自己的操作；模型本身仍然什么都不改。
    /// </para>
    /// </summary>
    private static string BuildSystemPrompt(string digest, string? userName, bool hasTools, bool hasActions,
                                            string templateId)
    {
        // ⚠️ 移植：上游用 C# 11 的原始字符串（$"""..."""），net6 + LangVersion 10 不支持 ⇒
        //    改成逐字字符串（@"..."）拼接；换行与缩进语义保持与上游一致。
        var toolLine = hasTools
            ? "- 需要更细的数据时（磁盘明细、已装软件清单、开机启动项等），可以调用工具查询。\n- 可以检索站内软件库，帮用户挑选软件。\n- 应用内有「电教指南库」教程文章：用户问到具体操作步骤时，可以先用 list_documents 找、再用 read_document 读正文，转述时注明文章标题。"
            : "- ⛔ 工具当前没有启用：不要声称要调用工具，不要输出任何 `<tool_call>`、XML 或 JSON 形式的调用语句，也不要描述你打算怎么调用。本机数据只有下面这一份，缺什么就直说没有。\n- ⛔ 无法联网检索、无法打开网页。";

        // 需求 27：只有 suggest_actions 真的在工具清单里时才提它 ——
        // 用户关了「工具总闸」还让模型去调，只会换来一次「未知工具」。
        var actionsLine = hasActions
            ? "- 用户的问题涉及换主题、查看外观设置、清理 AppData、打开系统功能，并确实要动手时，调用 suggest_actions 把按钮放到回答末尾。只放与问题直接相关的 1~3 个。"
            : "";

        var rule2 = hasTools
            ? "涉及本机状态、而下方数据不足时，先调用工具取数据，不要凭印象猜测。"
            : "下方数据里没有的，如实说明「本次未读取到」，不要推测，不要编造。";

        var rule3 = hasTools
            ? "推荐软件之前必须先调用 search_software_library，只能从检索结果里选，不要推荐站外软件。"
            : "推荐软件时只说出软件名称与用途，不要声称正在检索站内软件库。";

        var who = string.IsNullOrWhiteSpace(userName)
            ? "称呼：未设置（用「你」即可）"
            : $"称呼：{userName}";

        return "你是 ClassSoftwareHub 内置的 AI 助手，一个通用型的对话助手。\n\n" +
               "能力范围：\n" +
               "- 可以回答任何领域的问题，不限于电脑相关。\n" +
               "- 这台电脑的一份快照已经放在下方「本机数据」里，可以直接据此回答与这台机器有关的问题。\n" +
               toolLine + "\n" + actionsLine + "\n\n" +
               "必须遵守的三条：\n" +
               "1. 你不能修改这台电脑：不删文件、不改设置、不装软件、不结束进程。需要用户动手的地方，告诉他去哪个页面。\n" +
               "2. " + rule2 + "\n" +
               "3. " + rule3 + "\n\n" +
               "回答风格：\n" +
               "- 简体中文书面语，不使用口语和感叹号。\n" +
               "- 先给结论，再展开理由；用户问得深就给足细节，不要为了简短牺牲信息量。\n" +
               "- 需要分点时用列表，不要把一段话堆在一起。\n" +
               "- ⛔ 不要把「我要做什么」的过程写进回答里（例如\"我可以尝试调用工具\"\"让我先查一下\"），直接给结果。\n\n" +
               "[使用者]\n" + who + "\n\n" +
               TemplateSection(templateId) +
               "[本机数据]\n" + digest;
    }

    /// <summary>
    /// 助手模板预设文案（自上游 dv1.2.4 移植）：default = 空（通用助手不附加任何段落）。
    /// ⛔ 文案照上游原文一字不改。
    /// </summary>
    private static string TemplateSection(string templateId)
    {
        // ⚠️ 移植：同 BuildSystemPrompt —— 上游是原始字符串，这里改逐字字符串拼接；
        //    上游原始字符串每段以换行结尾，这里逐行补 \n，语义一致。
        return templateId switch
        {
            "course" =>
                "[助手模板：课件助手]\n" +
                "- 按课堂讲解组织回答：先给知识点，再给例题或板书提纲，最后留一句课堂小结。\n" +
                "- 语言面向学生，术语第一次出现时用一句话解释；不要堆无关背景。\n" +
                "- 数学、物理内容要写出规范表达式和已知条件。\n",
            "solver" =>
                "[助手模板：解题助手]\n" +
                "- 先给解题思路与步骤，再给最终答案；步骤之间标明依据。\n" +
                "- 数学题使用规范表达式，必要时给出定义域、单位和易错点。\n" +
                "- 题目条件不足时，先说明缺什么，不要强行假设。\n",
            "coder" =>
                "[助手模板：代码助手]\n" +
                "- 给出可运行的代码片段，说明依赖、入口和使用方式；注释保持简洁。\n" +
                "- 指出代码的边界条件、异常处理与可能风险；不要省略关键错误处理。\n" +
                "- 优先使用当前平台通用写法，避免引入用户环境里不存在的依赖。\n",
            _ => "",
        };
    }

    /// <summary>
    /// 裁剪历史。
    /// <para>
    /// ⛔⛔ 必须**按回合裁剪**。逐条 <c>RemoveAt</c> 的落点可以正好切在
    /// 「assistant(tool_calls) → tool(result)」这一组中间：assistant 被删掉、tool 留下，
    /// 下一次请求服务端直接 400 ——`Messages with role 'tool' must be a response to a preceding
    /// message with 'tool_calls'`。这类错误只在"攒够消息 + 恰好调过工具"时才复现，
    /// 手测几乎撞不上，所以裁剪单位必须是**整个回合**，不能是单条消息。
    /// </para>
    /// <para>
    /// 回合 = 一条 user 起到下一条 user 之前（含中间所有 assistant / tool）。
    /// 永远保住 system 与**最后一个回合**（用户这次问的话），否则等于答非所问。
    /// </para>
    /// </summary>
    /// <param name="contextLimitChars">用户给这条模型设的近似字符预算，0 = 不限。</param>
    private void TrimHistory(int contextLimitChars = 0)
    {
        var system = _messages.Count > 0 && _messages[0].Role == "system" ? _messages[0] : null;
        var body = system is null ? _messages.ToList() : _messages.Skip(1).ToList();

        // 开头若有不以 user 起始的残段（历史被更早的版本裁过 / 手工改过），单独算作第 0 个回合
        var turns = new List<List<AiMessage>>();
        foreach (var message in body)
        {
            if (message.Role == "user" || turns.Count == 0) turns.Add(new List<AiMessage>());
            turns[^1].Add(message);
        }

        var drop = 0;
        while (turns.Count - drop > 1)
        {
            var count = (system is null ? 0 : 1) + turns.Skip(drop).Sum(t => t.Count);
            var chars = turns.Skip(drop).SelectMany(t => t).Sum(TokenChars);

            var overCount = count > MaxHistoryMessages;
            var overChars = contextLimitChars > 0 && chars > contextLimitChars;
            if (!overCount && !overChars) break;

            drop++;
        }

        if (drop > 0)
        {
            _messages.Clear();
            if (system is not null) _messages.Add(system);
            foreach (var turn in turns.Skip(drop)) _messages.AddRange(turn);

            // 丢掉的这部分不直接销毁：攒起来，够量了压成一段要点拼进 system。
            // ⚠️ 别在这里同步调模型 —— 本方法在每轮请求前都会跑，压一次就多一次往返。
            foreach (var turn in turns.Take(drop)) _pendingDrop.AddRange(turn);

            AppLog.Step("hubai", $"历史裁剪｜丢弃回合={drop}｜保留条数={_messages.Count}");
        }

        EnsureToolPairing();
    }

    /// <summary>一条消息占的近似字符数（思考过程也要算，它同样占上下文）。</summary>
    private static int TokenChars(AiMessage message) =>
        message.Content.Length + (message.Reasoning?.Length ?? 0);

    /// <summary>
    /// 兜底：保证 <c>tool</c> 消息永远有配对的 <c>assistant.tool_calls</c>，反之亦然。
    /// <para>
    /// 按回合裁剪本身不会产生孤儿；这里防的是**历史里本来就有的破损结构**
    /// （更早的版本逐条裁过、或存档来自旧格式）。OpenAI 兼容接口对这类结构一律直接 400，不容错。
    /// </para>
    /// <para>
    /// ⛔⛔ **摘除必须整组摘，这是这个函数最容易写错的地方**。
    /// 以前是「边遍历边把 tool 消息 <c>Add</c> 进结果，发现这组没答全再 <c>RemoveAt(owner)</c>」——
    /// 只摘掉发起方 assistant，已经加进去的那几条 tool 就留在了结果里，成了
    /// 「前面没有 tool_calls 的 tool 消息」，服务端照样 400（防 400 的函数自己制造 400）。
    /// 现在的做法：一组 <c>tool</c> 消息**先暂存在待定列表里**，
    /// 等这组关上且答全了才整体落进 rebuilt；没答全就整组丢弃，不需要算下标位移。
    /// </para>
    /// <para>
    /// 触发场景（用户侧看是"同一个会话突然每问必报错，只能新建对话"）：
    /// 模型一轮点了两个工具，第一个跑完、第二个没跑用户就点了「停止」，历史里留下半应答的工具组。
    /// </para>
    /// </summary>
    private void EnsureToolPairing()
    {
        // ⚠️ 这里**不能**再写「一条 tool 都没有就提前返回」。
        //    以前那行是为了省一次遍历，代价是漏掉了反方向：历史里可能有「assistant 带 tool_calls、
        //    后面一条 tool 都没有」的破损结构（存档裁在工具组中间、或旧版本写坏），
        //    它同样会被服务端 400 打回，而早退让这个函数对它视而不见。
        //    现在的循环方向本身就覆盖两侧，早退只会让说明与行为对不上，删掉即可。

        var rebuilt = new List<AiMessage>(_messages.Count);

        // ── 当前这一组 tool_calls 的状态 ──
        HashSet<string>? awaiting = null;        // 还没等到应答的调用 id；null = 当前不在组里
        var ownerIndex = -1;                      // 发起方 assistant 在 rebuilt 里的下标
        var pendingTools = new List<AiMessage>(); // ⚠️ 本组**已配上对**的 tool 消息，暂不落进 rebuilt
        var dropped = 0;

        void CloseToolGroup()
        {
            if (awaiting is null) return;

            var missing = awaiting;
            var index = ownerIndex;
            var tools = pendingTools;

            awaiting = null;
            ownerIndex = -1;
            pendingTools = new List<AiMessage>();

            // 防御：awaiting 与 ownerIndex 是同时设置/同时清空的一对，理论上走不到这里。
            // 真走到了也绝不能拿 -1 去索引 —— 一个 ArgumentOutOfRange 会把整轮对话打断，
            // 而工具结果本来就只是中间态，丢掉不影响后续。
            if (index < 0)
            {
                dropped += tools.Count;
                return;
            }

            // 答全了：发起方已经在 rebuilt 里（位置上也对），把它的 tool 结果按原顺序补在它后面。
            // 关闭只发生在遇到下一条非 tool 消息时，所以此刻 rebuilt 末尾正是这一组。
            // ⚠️ 只有这条分支会把 tool 消息落进 rebuilt —— 这就是"不会有孤儿 tool"的保证。
            if (missing.Count == 0)
            {
                rebuilt.AddRange(tools);
                return;
            }

            // 没答全 —— 这组留着服务端照样报错，**连发起方带工具结果整组摘掉**。
            // ⚠️ 工具结果停在 pendingTools 里、从来就没进过 rebuilt，所以"整组摘除"只需要处理
            //    发起方这一条，不需要算 RemoveAt 的下标位移（老代码正是在这里留下孤儿的）。
            //    而缺了应答的 assistant.tool_calls 本身也是硬错误：每个 tool_call id 都必须有一条 tool 回应。
            var owner = rebuilt[index];
            if (string.IsNullOrWhiteSpace(owner.Content))
            {
                // 这一轮本来就只是为了调工具、没说人话：整条删掉，否则服务端会报
                // `content or tool_calls must be set`。
                rebuilt.RemoveAt(index);
            }
            else
            {
                // 已经对用户说出口的话不能删（会让对话出现断层），只把 tool_calls 摘掉留正文。
                rebuilt[index] = new AiMessage(owner.Role, owner.Content) { Reasoning = owner.Reasoning };
            }

            // 只用于日志：发起方 1 条 + 它的工具结果若干条
            dropped += tools.Count + 1;
        }

        foreach (var message in _messages)
        {
            if (message.Role == "tool")
            {
                // 有主（id 在等待集合里）就先进暂存区；没主就是历史里天然的孤儿，直接丢
                if (awaiting is not null && message.ToolCallId is { } id && awaiting.Remove(id))
                    pendingTools.Add(message);
                else
                    dropped++;

                continue;
            }

            CloseToolGroup();

            if (message.Role == "assistant" && message.ToolCalls is { Count: > 0 } calls)
            {
                awaiting = new HashSet<string>(calls.Select(c => c.Id), StringComparer.Ordinal);
                // 先记下标、再 Add：ownerIndex 指向的就是下面这条 assistant
                ownerIndex = rebuilt.Count;
            }

            rebuilt.Add(message);
        }

        CloseToolGroup();

        if (dropped == 0) return;

        _messages.Clear();
        _messages.AddRange(rebuilt);
        AppLog.Step("hubai", $"历史修复｜动作=清除无法配对的工具调用/结果｜条数={dropped}");
    }

    private static string DescribeTool(string id) => id switch
    {
        "get_machine_snapshot" => "正在读取本机概况",
        "list_disk_folders" => "正在统计目录占用，可能需要一会儿",
        "search_software_library" => "正在检索软件库",
        "list_installed_apps" => "正在核对已安装的软件",
        "list_startup_items" => "正在读取开机启动项",
        "list_documents" => "正在浏览电教指南库",
        "read_document" => "正在阅读文档正文",
        _ => "正在处理",
    };

    /// <summary>工具跑完后留在对话流里的痕迹文案（过去式，和 <see cref="DescribeTool"/> 的进行式区分）。</summary>
    private static string DescribeToolDone(string id) => id switch
    {
        "get_machine_snapshot" => "已读取本机概况",
        "list_disk_folders" => "已统计目录占用",
        "search_software_library" => "已检索软件库",
        "list_installed_apps" => "已核对已安装软件",
        "list_startup_items" => "已读取开机启动项",
        "list_documents" => "已浏览电教指南库",
        "read_document" => "已阅读文档正文",
        _ => "已完成一次工具调用",
    };
}
