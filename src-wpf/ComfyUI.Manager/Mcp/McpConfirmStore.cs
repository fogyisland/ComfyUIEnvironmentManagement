using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

namespace ComfyUI.Manager.Mcp;

/// <summary>
/// v1.0.0.x (2026-11-01) T8:破坏性操作的<b>二次确认票据</b>(confirmToken)。
///
/// <para><b>流程</b>:AI 调 <c>xxx_preview</c>(只读)→ 拿到「将要发生什么」的
/// 结构化清单 + 一个 <c>confirmToken</c> → 把清单念给用户 → 用户同意 →
/// AI 调 <c>xxx(targetId, confirmToken)</c>。没有票据 / 票据不匹配 ⇒ 拒绝执行。</para>
///
/// <para><b>三条不变量</b>(逐条对应 spec §7.4 的「两个实现陷阱」+ 用户 D4):
/// <list type="number">
/// <item><description><b>一次性</b> —— 票据被成功消费一次即失效;</description></item>
/// <item><description><b>绑定 (tool 名, 目标 id)</b> —— 用 <c>env_delete</c> 的票据
/// 去调 <c>node_uninstall</c> 会失败;</description></item>
/// <item><description><b>有 TTL</b> —— 默认 5 分钟,过期即失效。</description></item>
/// </list></para>
///
/// <para><b>🔴 为什么「先比对 token 再删票据」(spec §7.4 陷阱 #1)</b>:
/// 若先删后比,任何一次<b>令牌错误</b>的尝试都会顺手把那张<b>有效</b>票据销毁
/// ⇒ AI 猜错 token(很常见)就作废了用户刚拿到的那张 ⇒ 用户被迫重复确认;
/// 更糟的是任何能发请求的一方都能反复用错 token 把票据打掉 ⇒ <b>确认流程被 DoS</b>。
/// ⇒ 本实现:先 <c>TryGetValue</c>(不删)→ 比对 → <b>匹配才</b>原子删除。</para>
///
/// <para><b>🔴 为什么 key 要带分隔符</b>(spec §7.4 陷阱 #2):
/// 无分隔符的拼接会让 <c>("env_delete","abc")</c> 与 <c>("env_delet","eabc")</c>
/// 撞成同一个 key ⇒ 静默的票据串用。
/// ⇒ 这里用 ASCII Unit Separator(0x1F)作分隔符 ——
/// 它<b>不会出现在 tool 名里</b>(tool 名是注册表里的固定常量)。
/// ⚠️ fix round 1(M-3):**目标 id 里是可能出现 0x1F 的** ——
/// <c>McpConfirmGuard.NodeTargetId</c>(T9)故意把 0x1F 编进 targetId
/// ⇒ 真实前提是「<b>toolName 不含分隔符</b>」,而不是「targetId 不含分隔符」。
/// (两者拼进同一个 key,分隔符只需保证**第一段**不含它即可区分边界。)
/// ⚠️ 源码里写<b>转义序列</b> <c>"\u001f"</c> 而不是字面控制字符:
/// 字面控制字符在编辑器 / 复制粘贴 / grep 里都容易丢失(本项目已经吃过一次亏),
/// 转义序列等价且可读。</para>
///
/// <para><b>🔴 DI 里必须注册成 singleton</b>(Ruling 87)——
/// 否则 preview 与 execute 拿到<b>两个不同的 store</b> ⇒ preview 签的票
/// execute 根本看不到 ⇒ <b>所有破坏性操作永远执行不了</b>。
/// ⇒ T12 装配时:<c>services.AddSingleton<McpConfirmStore>();</c></para>
///
/// <para><b>线程安全</b>:内部用 <see cref="ConcurrentDictionary{TKey, TValue}"/>;
/// 消费走 <c>TryRemove(KeyValuePair)</c> —— 只有当<b>存储的值</b>与取出的那一条
/// 相等时才真删 ⇒ 并发下两个调用者只有一个能消费成功(其余拿到 false),
/// 且「取票 → 比对 → 删票」期间若有人重新 <see cref="Issue"/> 了新票,
/// 旧票的消费会正确地失败。</para>
/// </summary>
public sealed class McpConfirmStore
{
    /// <summary>默认票据有效期 —— 5 分钟(spec §7.4「短期缓存(如 5 分钟)」)。</summary>
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromMinutes(5);

    /// <summary>票据条目的存储 key 分隔符 —— ASCII Unit Separator(0x1F)。</summary>
    private const char KeySeparator = '\u001f';

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly TimeSpan _ttl;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// 票据有效期 —— 只读。
    ///
    /// <para><b>为什么要暴露它</b>(T9 review Minor #6):
    /// preview 的返回体里有一项 <c>expires_in_seconds</c> —— 那是<b>给 AI 看的</b>:
    /// AI 据此决定「还来不来得及让用户点确认」。若它写的是常量
    /// <see cref="DefaultTtl"/>(5 分钟),而实际注入的 store 用的是别的 TTL
    /// (比如测试里为了加速而给的 30 秒,或将来做成可配置项),
    /// AI 看到的期限就是<b>假的</b> ⇒ 可能让用户慢慢确认,回来发现票已过期。
    /// ⇒ 一律读<b>实例自己的</b> TTL。</para>
    /// </summary>
    public TimeSpan Ttl => _ttl;

    /// <summary>创建票据存储。</summary>
    /// <param name="ttl">
    /// 票据有效期。<b>null ⇒ <see cref="DefaultTtl"/>(5 分钟)</b>。
    /// ⚠️ 不接受 ≤ 0 的值 —— 零/负 TTL 意味着票据签发即过期,
    /// 那种「永远确认不了」的状态应该在构造时就炸掉,而不是让 AI 在运行时撞墙。
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="ttl"/> ≤ 0。</exception>
    public McpConfirmStore(TimeSpan? ttl = null)
        : this(ttl, TimeProvider.System)
    {
    }

    /// <summary>创建票据存储(<b>注入时间源</b>的重载,供测试用假时间)。</summary>
    /// <param name="ttl">票据有效期;null ⇒ <see cref="DefaultTtl"/>。</param>
    /// <param name="timeProvider">
    /// 时间源。生产环境传 <see cref="TimeProvider.System"/>;
    /// 测试传可控的假实现 ⇒ 过期用例<b>确定性、零等待、零 flaky</b>。
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="ttl"/> ≤ 0。</exception>
    /// <exception cref="ArgumentNullException"><paramref name="timeProvider"/> 为 null。</exception>
    /// <remarks>
    /// 🔴 fix round 1(M-7):本构造器是 <b>internal</b> 而非 public ——
    /// MS DI 会挑「参数最多的可满足构造器」,若本构造器是 public 且容器恰好注册了
    /// <c>TimeProvider</c>,容器会挑中它 ⇒ 而它的 <paramref name="ttl"/>
    /// <b>没有默认值</b>(不像公开那个写了 <c>= null</c>)⇒ 容器得自己解析
    /// <c>TimeSpan?</c> ⇒ 行为随 DI 版本而异(可能回落 null,也可能抛「无法解析 TimeSpan」)。
    /// ⇒ 改成 internal 后,DI 永远只看到<b>一个</b>公开构造器,歧义归零。
    /// ⚠️ 测试仍可用:<c>ComfyUI.Manager.csproj</c> 已配
    /// <c>InternalsVisibleTo("ComfyUI.Manager.Tests")</c>。
    /// </remarks>
    internal McpConfirmStore(TimeSpan? ttl, TimeProvider timeProvider)
    {
        var effectiveTtl = ttl ?? DefaultTtl;
        if (effectiveTtl <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(ttl),
                effectiveTtl,
                "票据有效期必须为正 —— 否则票据签发即过期,确认流程永远走不通");
        }

        _ttl = effectiveTtl;
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    /// <summary>
    /// 签发一张票据,绑定 (<paramref name="toolName"/>, <paramref name="targetId"/>)。
    /// </summary>
    /// <param name="toolName">工具名(如 <c>env_delete</c>)。</param>
    /// <param name="targetId">目标 id(env id / node id / job 标识)。</param>
    /// <returns>票据 token(32 字节随机 → <b>64 个 hex 字符</b>(即 256 位)<b>小写</b> hex)。</returns>
    /// <remarks>
    /// <para>对<b>同一</b> (tool 名, 目标 id) 再次签发 ⇒ <b>覆盖</b>旧票据
    /// (旧 token 立即失效)。这是有意的:重新 preview 意味着「刚才那份清单作废」,
    /// 让旧 token 继续可用反而会执行一份用户没看过的清单。</para>
    /// <para>⚠️ token 是<b>小写 hex</b>,比对是<b>大小写敏感</b>的 ⇒ 请原样复制。
    /// (hex 天然大小写等价,但放宽比对会让「token 是不是被篡改过」失去判据,
    /// 而 spec §7.4 只要求「32 字节随机 → hex」,没要求大小写不敏感。)</para>
    /// </remarks>
    /// <exception cref="ArgumentException">
    /// <paramref name="toolName"/> 或 <paramref name="targetId"/> 为 null / 空白。
    /// </exception>
    public string Issue(string toolName, string targetId)
    {
        RequireNotBlank(toolName, nameof(toolName));
        RequireNotBlank(targetId, nameof(targetId));

        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        var key = Key(toolName, targetId);
        _entries[key] = new Entry(token, _timeProvider.GetUtcNow().Add(_ttl));
        return token;
    }

    /// <summary>
    /// 尝试消费一张票据 —— 成功即<b>一次性</b>失效。
    /// </summary>
    /// <param name="toolName">工具名。</param>
    /// <param name="targetId">目标 id。</param>
    /// <param name="token">要消费的票据 token。</param>
    /// <returns>
    /// <c>true</c> = 票据有效且已被消费;<c>false</c> = 票据不存在 / 过期 / 不匹配。
    /// </returns>
    /// <remarks>
    /// <para><b>🔴 顺序至关重要</b>(spec §7.4 陷阱 #1):本方法<b>先比对再删</b> ——
    /// token 不匹配时<b>不删除</b>任何条目,有效票据得以保留。
    /// 反过来做(先删后比)会让一次猜错的 token 把用户刚拿到的票据直接作废。</para>
    /// </remarks>
    /// <exception cref="ArgumentException">
    /// <paramref name="toolName"/> 或 <paramref name="targetId"/> 为 null / 空白。
    /// </exception>
    public bool TryConsume(string toolName, string targetId, string token)
    {
        RequireNotBlank(toolName, nameof(toolName));
        RequireNotBlank(targetId, nameof(targetId));

        var key = Key(toolName, targetId);

        // 第 1 步:取(不删)。
        if (!_entries.TryGetValue(key, out var entry))
        {
            return false;
        }

        // 第 2 步:过期判定 —— 顺手把过期条目清掉(不消费别人的过期票)。
        //
        // 🔴 fix round 1(I-1):这里必须用**原子 KVP 形式**删除,不能用 TryRemove(key) ——
        // TryRemove(key) 删的是「当前那一条」,未必是我们取到的那张过期票。
        // 取票(第 1 步)与删票之间,若另一方对同一 (tool, target) 重新 Issue
        // (AI 重新 preview 的典型场景),TryRemove(key) 会把**那张刚签发的新票**删掉
        // ⇒ 用户刚拿到的有效 confirmToken 凭空消失 ⇒ execute 报 CONFIRM_INVALID
        // ⇒ AI 被迫重新 preview。
        // TryRemove(KeyValuePair) 只在「存储的值 == 我们取到的那一条」时才真删
        // ⇒ 期间被覆盖过就不会误删新票(与第 4 步同构)。
        if (entry.ExpiresAt <= _timeProvider.GetUtcNow())
        {
            _entries.TryRemove(new KeyValuePair<string, Entry>(key, entry));
            return false;
        }

        // 第 3 步:比对 token —— 不匹配时【原样保留】票据(Ruling 83)。
        //         token 为 null / 空白 ⇒ 必然不匹配,但同样不消费票据。
        if (string.IsNullOrEmpty(token))
        {
            return false;
        }

        var expected = Encoding.UTF8.GetBytes(entry.Token);
        var actual = Encoding.UTF8.GetBytes(token);

        // FixedTimeEquals 在长度不等时返回 false(不抛异常)⇒ 无需额外判长度。
        if (!CryptographicOperations.FixedTimeEquals(expected, actual))
        {
            return false;
        }

        // 第 4 步:匹配 ⇒ 原子删除(满足「一次一用」)。
        //         TryRemove(KeyValuePair) 只在【存储的值】与 entry 相等时才真删 ——
        //         若期间有人重新 Issue 过,旧票的消费会正确地失败。
        return _entries.TryRemove(new KeyValuePair<string, Entry>(key, entry));
    }

    /// <summary>
    /// 清掉所有<b>已过期</b>的票据(未过期的保留)。
    /// </summary>
    /// <remarks>可由后台定时调用;不调用也不会出错(过期票在消费时同样会被拒)。</remarks>
    public void Purge()
    {
        var now = _timeProvider.GetUtcNow();
        foreach (var kv in _entries)
        {
            if (kv.Value.ExpiresAt <= now)
            {
                // 🔴 fix round 1(I-1):必须用原子 KVP 形式删除 ——
                // foreach 拿到的是**枚举快照**,在枚举与删除之间该 key 可能已被
                // 重新 Issue 覆盖 ⇒ TryRemove(kv.Key) 会把那张新票删掉。
                // TryRemove(KeyValuePair) 只在「存储的值 == 快照里那一条」时才真删。
                _entries.TryRemove(kv);
            }
        }
    }

    /// <summary>当前<b>未过期</b>票据的数量 —— 供测试与诊断使用。</summary>
    internal int CountLiveEntries()
    {
        var now = _timeProvider.GetUtcNow();
        var count = 0;
        foreach (var kv in _entries)
        {
            if (kv.Value.ExpiresAt > now)
            {
                count++;
            }
        }
        return count;
    }

    /// <summary>
    /// 拼出缓存 key —— <b>tool 名 + 0x1F 分隔符 + 目标 id</b>。
    /// </summary>
    /// <remarks>
    /// ⚠️ 分隔符不可省(spec §7.4 陷阱 #2):无分隔符时
    /// <c>("env_delete","abc")</c> 与 <c>("env_delet","eabc")</c> 会撞成同一个 key
    /// ⇒ 静默的票据串用(用 A 的票据能执行 B 的目标)。
    /// </remarks>
    private static string Key(string toolName, string targetId)
        => toolName + KeySeparator + targetId;

    private static void RequireNotBlank(string value, string paramName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("不能为空", paramName);
        }
    }

    /// <summary>
    /// 一张票据。tool 名 / 目标 id 已编码进 <b>字典 key</b>,
    /// 这里不必重复存(存了就是两份可能不一致的真相)。
    /// </summary>
    private sealed record Entry(string Token, DateTimeOffset ExpiresAt);
}
