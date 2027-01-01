using System.Diagnostics.CodeAnalysis;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Domain.FieldTypes;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Common;

/// <summary>
/// 給使用者看的訊息：<see cref="MessageText"/> 的鍵加參數（參數若是 <see cref="I18nText"/>，如欄位標籤、應用程式名稱，會依語系挑文字；也可以是另一個 <see cref="MessageRef"/> 或它的陣列），或還沒搬進字串表的字面值（字串可直接隱含轉換，舊呼叫端照常可用）。
/// 存在 <see cref="ServiceResult"/> 裡，到 WebAPI 才依請求語系解析，Application 層不用傳 locale。
/// </summary>
public sealed class MessageRef
{
    private readonly string? _literal;

    private MessageRef(string? key, object[] args, string? literal)
    {
        Key = key;
        Args = args;
        _literal = literal;
    }

    public string? Key { get; }
    public object[] Args { get; }

    public static MessageRef Of(string key, params object[] args) => new(key, args, null);

    /// <summary>欄位值驗證失敗（Domain 帶鍵與參數，見 <see cref="DynamicModules.Domain.FieldTypes.FieldErrors"/>）。</summary>
    public static MessageRef Of(FieldValueResult failed) => Of(failed.Error!, failed.ErrorArgs ?? []);

    public static MessageRef Literal(string text) => new(null, [], text);

    /// <summary>當另一則訊息的參數用：字面值剛好是字串表某一句的繁中原文時換成那個鍵，才會跟著外層翻譯（參數裡的字面值不翻譯）。</summary>
    internal MessageRef AsArgument() => _literal is not null && MessageText.KeyOfZh(_literal) is { } key ? Of(key) : this;

    /// <summary>null 轉成 null，與原本傳 null 訊息的行為相同。</summary>
    [return: NotNullIfNotNull(nameof(text))]
    public static implicit operator MessageRef?(string? text) => text is null ? null : Literal(text);

    /// <summary>
    /// 有鍵就沿 <paramref name="lc"/> 的退回鏈取 catalog 的文字（<see cref="I18nText"/> 參數用同一條鏈）；字面值原樣回傳。
    /// <paramref name="translateLiteral"/> 為 true 時，字面值剛好是字串表某一句（無參數）的繁中原文也翻譯，給還沒改成鍵的 <see cref="ServiceResult"/> 訊息用；
    /// 欄位錯誤不用，免得設計者自己寫的文字被系統譯文取代（語系包 i4c 計畫判斷 5）。
    /// </summary>
    public string Resolve(IMessageCatalog messages, LocaleContext lc, bool translateLiteral = false) =>
        Key is not null ? messages.Get(lc, Key, Args.Select(a => Argument(a, messages, lc)).ToArray())
        : translateLiteral && _literal is not null && MessageText.KeyOfZh(_literal) is { } key ? messages.Get(lc, key)
        : _literal ?? "";

    /// <summary>參數本身要翻譯的：多語文字沿同一條鏈挑；訊息（例如主詞）沿同一條鏈解析；一串訊息（例如語系名稱）用該語系的分隔符號接起來。</summary>
    private static object Argument(object arg, IMessageCatalog messages, LocaleContext lc) => arg switch
    {
        I18nText text => text.Resolve(lc),
        MessageRef message => message.Resolve(messages, lc),
        MessageRef[] list => string.Join(messages.Get(lc, MessageText.ListSeparator), list.Select(m => m.Resolve(messages, lc))),
        MessageJoin join => string.Join(messages.Get(lc, join.SeparatorKey), join.Items.Select(m => m.Resolve(messages, lc))),
        _ => arg,
    };

    /// <summary>
    /// 只認內建四語的舊路徑（給 log 與測試；正式回應走 catalog 多載）：<paramref name="fallbacks"/> 是退回鏈（null 時只有繁中），
    /// 經 <see cref="BuiltinMessageCatalog"/> 解析，內建四語的結果與改用 catalog 之前相同。
    /// </summary>
    public string Resolve(string? locale, bool translateLiteral = false, IReadOnlyList<string>? fallbacks = null) =>
        Resolve(BuiltinMessageCatalog.Instance, new LocaleContext(locale ?? I18nText.FallbackLocale, fallbacks ?? [I18nText.FallbackLocale]), translateLiteral);
}

/// <summary>以指定分隔鍵（例 <see cref="MessageText.ListSeparator"/>）串接的一串訊息，當 <see cref="MessageRef"/> 的參數用。</summary>
public sealed record MessageJoin(string SeparatorKey, IReadOnlyList<MessageRef> Items);
