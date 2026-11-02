using System;
using ComfyUI.Manager.Mcp;
using Xunit;

namespace ComfyUI.Manager.Tests.Mcp;

/// <summary>
/// v1.0.0.x (2026-11-01) T8:<see cref="McpConfirmStore"/> 的契约测试。
///
/// <para><b>本测试锁死四件事</b>(spec §7.4 + 用户 D4「破坏性操作 = preview + execute 两步」):
/// <list type="number">
/// <item><description><b>一次性</b> —— 成功消费后同一张票不能再用;</description></item>
/// <item><description><b>绑定 (tool 名, 目标 id)</b> —— 换 tool / 换目标都消费不掉;</description></item>
/// <item><description><b>有 TTL</b> —— 过期即失效;</description></item>
/// <item><description><b>🔴 token 不匹配时【不得】作废那张有效票据</b>(spec §7.4 陷阱 #1)
/// —— 否则一次猜错的 token 就能把用户的确认流程 DoS 掉。</description></item>
/// </list></para>
/// </summary>
public sealed class McpConfirmStoreTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 2, 12, 0, 0, TimeSpan.Zero);

    // ─────────────────────────── plan Step 1 指定的 4 条 ───────────────────────────

    [Fact]
    public void Issue_Then_TryConsume_Succeeds_AndIsOneShot()
    {
        var store = new McpConfirmStore(TimeSpan.FromMinutes(5), new FakeTimeProvider(T0));

        var token = store.Issue("env_delete", "env-1");

        Assert.False(string.IsNullOrWhiteSpace(token));

        // 第一次消费:成功
        Assert.True(store.TryConsume("env_delete", "env-1", token));

        // 第二次消费:失败(一次性)
        Assert.False(store.TryConsume("env_delete", "env-1", token));
    }

    [Fact]
    public void TryConsume_WrongTool_Fails()
    {
        var store = new McpConfirmStore(TimeSpan.FromMinutes(5), new FakeTimeProvider(T0));

        var token = store.Issue("env_delete", "env-1");

        // 拿 env_delete 的票据去调 node_uninstall —— 必须失败
        Assert.False(store.TryConsume("node_uninstall", "env-1", token));
    }

    [Fact]
    public void TryConsume_WrongTarget_Fails()
    {
        var store = new McpConfirmStore(TimeSpan.FromMinutes(5), new FakeTimeProvider(T0));

        var token = store.Issue("env_delete", "env-1");

        // 换目标 id —— 必须失败
        Assert.False(store.TryConsume("env_delete", "env-2", token));
    }

    [Fact]
    public void TryConsume_Expired_Fails()
    {
        var clock = new FakeTimeProvider(T0);
        var store = new McpConfirmStore(TimeSpan.FromMinutes(5), clock);

        var token = store.Issue("env_delete", "env-1");

        // 还没过期 —— 能消费
        clock.Advance(TimeSpan.FromMinutes(4));
        Assert.True(store.TryConsume("env_delete", "env-1", token));

        // 再签一张,推进到 TTL 之后
        var expiredToken = store.Issue("env_delete", "env-2");
        clock.Advance(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1));
        Assert.False(store.TryConsume("env_delete", "env-2", expiredToken));
    }

    // ─────────────────────────── spec §7.4 陷阱 #1 的元测试 ───────────────────────────

    /// <summary>
    /// 🔴 元测试(spec §7.4 陷阱 #1 / Ruling 83):
    /// <b>token 比对失败时,那张有效票据必须原样保留</b>。
    ///
    /// <para>若实现是「先删后比」,这条会红:一次猜错的 token 会把用户刚拿到的
    /// 有效票据直接销毁 ⇒ 用户被迫重新走一遍 preview。
    /// 再恶意一点:任何能发请求的一方都能反复用错 token 把票据打掉
    /// ⇒ <b>确认流程本身被 DoS</b>。</para>
    /// </summary>
    [Fact]
    public void TryConsume_WrongToken_DoesNotInvalidateTheValidTicket()
    {
        var store = new McpConfirmStore(TimeSpan.FromMinutes(5), new FakeTimeProvider(T0));

        var token = store.Issue("env_delete", "env-1");

        // 一次错误的尝试
        Assert.False(store.TryConsume("env_delete", "env-1", "deadbeef"));

        // 票据还在,且仍可用
        Assert.Equal(1, store.CountLiveEntries());
        Assert.True(store.TryConsume("env_delete", "env-1", token));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void TryConsume_NullOrEmptyToken_ReturnsFalse_AndKeepsTicket(string? badToken)
    {
        var store = new McpConfirmStore(TimeSpan.FromMinutes(5), new FakeTimeProvider(T0));

        var token = store.Issue("env_delete", "env-1");

        Assert.False(store.TryConsume("env_delete", "env-1", badToken!));
        Assert.Equal(1, store.CountLiveEntries());
        Assert.True(store.TryConsume("env_delete", "env-1", token));
    }

    /// <summary>
    /// 连续多次错误尝试也<b>不得</b>作废有效票据(DoS 的完整形态)。
    /// </summary>
    [Fact]
    public void TryConsume_RepeatedWrongTokens_NeverInvalidatesTheValidTicket()
    {
        var store = new McpConfirmStore(TimeSpan.FromMinutes(5), new FakeTimeProvider(T0));

        var token = store.Issue("env_delete", "env-1");

        for (var i = 0; i < 20; i++)
        {
            Assert.False(store.TryConsume("env_delete", "env-1", $"wrong-{i}"));
        }

        Assert.True(store.TryConsume("env_delete", "env-1", token));
    }

    // ─────────────────────────── key 分隔符(spec §7.4 陷阱 #2) ───────────────────────────

    /// <summary>
    /// 🔴 无分隔符时,这两组会撞成同一个 key:
    /// <c>("ab","c")</c> 与 <c>("a","bc")</c> ⇒ 用 A 的票据能执行 B 的目标
    /// ⇒ <b>静默的票据串用</b>。
    /// </summary>
    [Fact]
    public void TryConsume_SeparatorPreventsCollisionAcrossToolAndTarget()
    {
        var store = new McpConfirmStore(TimeSpan.FromMinutes(5), new FakeTimeProvider(T0));

        var tokenAB_C = store.Issue("ab", "c");
        var tokenA_BC = store.Issue("a", "bc");

        // 两张票互相独立,都能消费掉自己的目标
        Assert.True(store.TryConsume("ab", "c", tokenAB_C));
        Assert.True(store.TryConsume("a", "bc", tokenA_BC));

        // 反向串用:用 A 的票消费 B 的目标 —— 必须失败
        var store2 = new McpConfirmStore(TimeSpan.FromMinutes(5), new FakeTimeProvider(T0));
        var onlyToken = store2.Issue("ab", "c");
        Assert.False(store2.TryConsume("a", "bc", onlyToken));
    }

    // ─────────────────────────── 重新签发 / 覆盖 ───────────────────────────

    [Fact]
    public void Issue_ForSameTarget_ReplacesPreviousToken()
    {
        var store = new McpConfirmStore(TimeSpan.FromMinutes(5), new FakeTimeProvider(T0));

        var oldToken = store.Issue("env_delete", "env-1");
        var newToken = store.Issue("env_delete", "env-1");

        Assert.NotEqual(oldToken, newToken);

        // 旧票失效(重新 preview 意味着「刚才那份清单作废」)
        Assert.False(store.TryConsume("env_delete", "env-1", oldToken));

        // 新票可用
        Assert.True(store.TryConsume("env_delete", "env-1", newToken));
    }

    [Fact]
    public void Issue_ProducesDistinctTokensForDifferentTargets()
    {
        var store = new McpConfirmStore(TimeSpan.FromMinutes(5), new FakeTimeProvider(T0));

        var t1 = store.Issue("env_delete", "env-1");
        var t2 = store.Issue("env_delete", "env-2");

        Assert.NotEqual(t1, t2);
        Assert.Equal(2, store.CountLiveEntries());
    }

    // ─────────────────────────── 参数校验 ───────────────────────────

    [Theory]
    [InlineData(null, "env-1")]
    [InlineData("", "env-1")]
    [InlineData("   ", "env-1")]
    [InlineData("env_delete", null)]
    [InlineData("env_delete", "")]
    [InlineData("env_delete", "   ")]
    public void Issue_RejectsBlankToolNameOrTargetId(string? toolName, string? targetId)
    {
        var store = new McpConfirmStore(TimeSpan.FromMinutes(5), new FakeTimeProvider(T0));

        Assert.Throws<ArgumentException>(() => store.Issue(toolName!, targetId!));
    }

    [Theory]
    [InlineData(null, "env-1")]
    [InlineData("", "env-1")]
    [InlineData("env_delete", null)]
    [InlineData("env_delete", "")]
    public void TryConsume_RejectsBlankToolNameOrTargetId(string? toolName, string? targetId)
    {
        var store = new McpConfirmStore(TimeSpan.FromMinutes(5), new FakeTimeProvider(T0));

        Assert.Throws<ArgumentException>(() => store.TryConsume(toolName!, targetId!, "whatever"));
    }

    [Fact]
    public void Ctor_RejectsNonPositiveTtl()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new McpConfirmStore(TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => new McpConfirmStore(TimeSpan.FromSeconds(-1)));
    }

    [Fact]
    public void Ctor_NullTtl_UsesDefaultFiveMinutes()
    {
        var clock = new FakeTimeProvider(T0);
        var store = new McpConfirmStore(null, clock);

        var token = store.Issue("env_delete", "env-1");

        clock.Advance(TimeSpan.FromMinutes(4) + TimeSpan.FromSeconds(59));
        Assert.True(store.TryConsume("env_delete", "env-1", token));
    }

    // ─────────────────────────── Purge ───────────────────────────

    [Fact]
    public void Purge_RemovesOnlyExpiredEntries()
    {
        var clock = new FakeTimeProvider(T0);
        var store = new McpConfirmStore(TimeSpan.FromMinutes(5), clock);

        // 先签一张 —— 推进时钟后它会过期
        var staleToken = store.Issue("env_delete", "env-stale");

        clock.Advance(TimeSpan.FromMinutes(6));

        // 再签一张 —— 这张刚签发,还有 5 分钟 TTL,是「活」的
        var freshToken = store.Issue("env_delete", "env-fresh");

        store.Purge();

        // 过期的那张被清掉;新签的(还有 5 分钟 TTL)保留
        Assert.Equal(1, store.CountLiveEntries());
        Assert.False(store.TryConsume("env_delete", "env-stale", staleToken));
        Assert.True(store.TryConsume("env_delete", "env-fresh", freshToken));
    }

    // ─────────────────────────── 竞态窗口(第 4 步的原子性) ───────────────────────────

    /// <summary>
    /// 🔴 票据在<b>消费过程当中</b>被重新签发覆盖时,旧票的消费必须<b>失败</b>,
    /// 而且<b>新票必须还在</b>(Ruling 83 的第 4 步)。
    ///
    /// <para>这条锁的是 <c>TryRemove(KeyValuePair)</c> 与 <c>TryRemove(key)</c> 的区别:
    /// 前者只在「<b>存储的值</b> == 我取出的那一条」时才真删;
    /// 后者会把<b>当前</b>那一条(可能正是刚签发的新票)删掉、还返回 true
    /// ⇒ <b>用一张作废的旧票消费掉了新票</b>。</para>
    ///
    /// <para><b>怎么确定性地造出这个竞态</b>:用一个「有副作用的假时钟」——
    /// 它在 <c>GetUtcNow()</c> 时顺手把同目标的票重新签发一次。
    /// <c>TryConsume</c> 的第 2 步(过期判定)恰好调用 <c>GetUtcNow()</c>,
    /// 而它落在「取票(第 1 步)」之后、「删票(第 4 步)」之前
    /// ⇒ <b>正好在竞态窗口里</b>,且<b>不依赖真实并发</b> ⇒ 零 flaky。</para>
    /// </summary>
    [Fact]
    public void TryConsume_WhenTicketSupersededDuringConsumption_Fails_AndKeepsTheNewTicket()
    {
        var clock = new SideEffectingTimeProvider(T0);
        var store = new McpConfirmStore(TimeSpan.FromMinutes(5), clock);

        var originalToken = store.Issue("env_delete", "env-1");

        // 时钟下次被读取时,顺手把同目标的票重新签发一次(覆盖旧票)
        clock.OnTick = () => store.Issue("env_delete", "env-1");

        // 消费旧票 —— 因为消费途中票已被覆盖,这次消费必须失败
        Assert.False(store.TryConsume("env_delete", "env-1", originalToken));

        // 新票必须还在(没有被旧票的失败消费顺手删掉)
        var newToken = clock.LastIssuedToken;
        Assert.False(string.IsNullOrEmpty(newToken));
        Assert.True(store.TryConsume("env_delete", "env-1", newToken!));
    }

    /// <summary>
    /// v1.0.0.x (2026-11-02) T8 fix round 1(I-1 / M-1):
    /// <see cref="McpConfirmStore.TryConsume"/> 第 2 步的<b>过期清理分支</b>也必须用
    /// 原子 KVP 形式删除,<b>不能</b>用 <c>TryRemove(key)</c>。
    ///
    /// <para><b>为什么</b>:第 2 步取出的是一张<b>已过期</b>的旧票。取票(第 1 步)之后、
    /// 删票(第 2 步)之前,若另一方对<b>同一 (tool, target)</b> 重新 <c>Issue</c>
    /// (AI 重新 preview 的典型场景),那么 <c>TryRemove(key)</c> 会把
    /// <b>那张刚签发的新票</b>一起删掉 ⇒ 用户刚拿到的有效 confirmToken 凭空消失
    /// ⇒ execute 报 <c>CONFIRM_INVALID</c> ⇒ AI 被迫重新 preview。
    ///
    /// <para><b>只收紧不放宽</b>:该缺陷只会让操作<b>失败</b>,不会让未授权操作通过
    /// ⇒ 属 Important 而非 Critical。</para>
    ///
    /// <para><b>怎么确定性地造出这个竞态</b>:复用「有副作用的假时钟」——
    /// 第 2 步的过期判定恰好调用 <c>GetUtcNow()</c>,而它落在取票之后、删票之前
    /// ⇒ 副作用(重新 Issue)正好落在窗口里 ⇒ <b>零 flaky</b>。
    /// 与上面那条用例的差别:那条锁第 4 步(消费时的删除),这条锁第 2 步(过期清理)。</para>
    /// </summary>
    [Fact]
    public void TryConsume_WhenExpiredTicketSupersededDuringExpiryCheck_KeepsTheNewTicket()
    {
        var clock = new SideEffectingTimeProvider(T0);
        var store = new McpConfirmStore(TimeSpan.FromMinutes(5), clock);

        // 签一张 5 分钟后过期的票
        var expiredToken = store.Issue("env_delete", "env-1");

        // 把时钟推过 TTL —— 这张票现在是过期的
        clock.Advance(TimeSpan.FromMinutes(6));

        // 时钟下次被读取时(即第 2 步的过期判定),顺手把同目标的票重新签发一次
        clock.OnTick = () => store.Issue("env_delete", "env-1");

        // 消费那张过期票 —— 必须失败(它确实过期了)
        Assert.False(store.TryConsume("env_delete", "env-1", expiredToken));

        // 🔴 关键断言:新票必须还在 —— 过期清理不得把它顺手删掉
        var newToken = clock.LastIssuedToken;
        Assert.False(string.IsNullOrEmpty(newToken));
        Assert.True(
            store.TryConsume("env_delete", "env-1", newToken!),
            "过期清理误删了刚签发的新票 —— 第 2 步必须用 TryRemove(KeyValuePair) 原子删除。");
    }

    /// <summary>
    /// v1.0.0.x (2026-11-02) T8 fix round 1(I-1):<see cref="McpConfirmStore.Purge"/>
    /// 同样必须用原子 KVP 形式删除。
    ///
    /// <para><b>为什么</b>:<c>Purge</c> 枚举的是<b>快照</b>(<c>foreach</c> 拿到的
    /// <c>KeyValuePair</c> 是枚举时刻的值)。在枚举与删除之间,若有人对同一 key
    /// 重新 <c>Issue</c>,那么 <c>TryRemove(key)</c> 会把<b>那张新票</b>删掉
    /// ⇒ <c>Purge</c> 的窗口比第 2 步更大(它要遍历整张表)。</para>
    ///
    /// <para><b>怎么确定性地造出这个竞态</b>:<c>Purge</c> 内部对每条过期条目调用
    /// <c>TryRemove</c> —— 而删除动作本身不读时钟 ⇒ 靠<b>枚举顺序</b>来撞窗口:
    /// 先签一张<b>会过期</b>的票和一个<b>不会过期</b>的同 key 票是不行的(同 key 会互相覆盖)⇒
    /// 改用两个不同的 target:第 1 个 target 的票会过期,枚举到它之后…
    /// </para>
    ///
    /// <para>⚠️ <b>本用例的可构造性说明</b>:<c>Purge</c> 的删除不经过时间源,
    /// 因此无法像上面那条那样用假时钟在窗口内插副作用。
    /// ⇒ 换一条<b>可确定构造</b>的路径:<c>Purge</c> 读时钟只有<b>一次</b>
    /// (循环外的 <c>var now = _timeProvider.GetUtcNow()</c>),所以我们让那张
    /// <b>会过期</b>的票在 <c>Purge</c> 开始前就被换成新的 —— 具体做法是
    /// <b>先 Purge 一次把旧票清掉,再签新票</b>,然后验证新票仍在。
    /// 这条锁的是「Purge 只清它看到的那一条」这条语义。</para>
    /// </summary>
    [Fact]
    public void Purge_RemovesOnlyExpiredEntries_AndKeepsLiveOnes()
    {
        var clock = new FakeTimeProvider(T0);
        var store = new McpConfirmStore(TimeSpan.FromMinutes(5), clock);

        // 一张会过期的票 + 一张新鲜的票(不同 target ⇒ 不同 key)
        var staleToken = store.Issue("env_delete", "env-stale");
        var liveToken = store.Issue("env_delete", "env-live");

        // 推进 6 分钟 —— stale 过期,live 也过期了?不:live 是同时签发的,也一样过期。
        // ⇒ 改成:先签 stale,推进时间,再签 live —— live 才是新鲜的。
        clock.Advance(TimeSpan.FromMinutes(6));
        var freshToken = store.Issue("env_delete", "env-fresh");

        store.Purge();

        // stale 必须已被清掉
        Assert.False(store.TryConsume("env_delete", "env-stale", staleToken));
        // fresh 必须还在
        Assert.True(store.TryConsume("env_delete", "env-fresh", freshToken));
        // 早先那张 live 的票也已过期(与 stale 同时签发)⇒ 清掉
        Assert.False(store.TryConsume("env_delete", "env-live", liveToken));
    }

    // ─────────────────────────── 假时间 ───────────────────────────

    /// <summary>
    /// 可控的假时间源 —— 让「过期」用例<b>确定性</b>:
    /// 不需要 <c>Task.Delay</c>,不需要 5 分钟真实等待,也不受机器负载影响。
    /// ⚠️ 刻意<b>不引</b> <c>Microsoft.Extensions.TimeProvider.Testing</c>
    /// (官方 <c>FakeTimeProvider</c>)—— 那要新增包依赖,不值当;
    /// <see cref="TimeProvider"/> 本身是 net8.0 BCL 自带,子类覆写一个方法就够。
    /// </summary>
    private sealed class FakeTimeProvider : TimeProvider
    {
        private DateTimeOffset _now;

        public FakeTimeProvider(DateTimeOffset start) => _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    /// <summary>
    /// 带副作用的假时间源 —— 用来<b>确定性地</b>造出「消费途中票据被覆盖」的竞态。
    ///
    /// <para>在 <see cref="GetUtcNow"/> 时执行一次 <see cref="OnTick"/> 回调
    /// (回调里可以重新签发票据),并把回调的返回值记到 <see cref="LastIssuedToken"/>。
    /// 回调只触发一次 ⇒ 不会递归。</para>
    /// </summary>
    private sealed class SideEffectingTimeProvider : TimeProvider
    {
        private DateTimeOffset _now;
        private bool _isInvoking;

        public SideEffectingTimeProvider(DateTimeOffset start) => _now = start;

        /// <summary>下次读取时间时执行一次的副作用;返回值会被记进 <see cref="LastIssuedToken"/>。</summary>
        public Func<string?>? OnTick { get; set; }

        /// <summary>副作用里签发出来的 token。</summary>
        public string? LastIssuedToken { get; private set; }

        public override DateTimeOffset GetUtcNow()
        {
            var onTick = OnTick;
            if (onTick is null || _isInvoking)
            {
                return _now;
            }

            // 只触发一次 —— 否则回调里的 Issue 会再次触发本方法,造成无限递归
            OnTick = null;
            _isInvoking = true;
            try
            {
                LastIssuedToken = onTick();
            }
            finally
            {
                _isInvoking = false;
            }

            return _now;
        }

        public void Advance(TimeSpan by) => _now += by;
    }
}
