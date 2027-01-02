using System.Numerics;
using Line.Framework.Video;
using TedToolkit.Assertions;
using TedToolkit.Assertions.Attributes;

namespace Line.Framework;

/// <summary>
/// 断言项：枚举/标志位组合至少包含一个位。
/// <para>用于把「不能为空标志集」这类调用方前置条件写成可生成的 Precondition 属性。</para>
/// </summary>
[AssertionMethodName("BeNonEmptyFlags")]
internal readonly struct BeNonEmptyFlags<TEnum> : IAssertionItem<TEnum>
    where TEnum : struct, Enum
{
    public bool IsPassed(TEnum subject) => !subject.Equals(default(TEnum));

    public string GenerateMessage(scoped in ObjectAssertion<TEnum> assertion) =>
        assertion.GetAssertionItemMessage("be non-empty flags");
}

/// <summary>断言项：流可写。</summary>
[AssertionMethodName("BeWritableStream")]
internal readonly struct BeWritableStream : IAssertionItem<Stream>
{
    public bool IsPassed(Stream subject) => subject.CanWrite;

    public string GenerateMessage(scoped in ObjectAssertion<Stream> assertion) =>
        assertion.GetAssertionItemMessage("be writable");
}

/// <summary>断言项：流可定位（支持 Seek）。</summary>
[AssertionMethodName("BeSeekableStream")]
internal readonly struct BeSeekableStream : IAssertionItem<Stream>
{
    public bool IsPassed(Stream subject) => subject.CanSeek;

    public string GenerateMessage(scoped in ObjectAssertion<Stream> assertion) =>
        assertion.GetAssertionItemMessage("be seekable");
}

/// <summary>断言项：视频格式的宽高都为正。</summary>
[AssertionMethodName("BePositiveVideoFormat")]
internal readonly struct BePositiveVideoFormat : IAssertionItem<VideoFormat>
{
    public bool IsPassed(VideoFormat subject) => subject.Width > 0 && subject.Height > 0;

    public string GenerateMessage(scoped in ObjectAssertion<VideoFormat> assertion) =>
        assertion.GetAssertionItemMessage("have positive dimensions");
}

/// <summary>断言项：字符串非空（非 null 且非空串）。</summary>
[AssertionMethodName("BeNonEmptyString")]
internal readonly struct BeNonEmptyString : IAssertionItem<string>
{
    public bool IsPassed(string subject) => !string.IsNullOrEmpty(subject);

    public string GenerateMessage(scoped in ObjectAssertion<string> assertion) =>
        assertion.GetAssertionItemMessage("be non-empty");
}
