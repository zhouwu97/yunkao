using YunKao.Core.Models;
using YunKao.Core.Services;

namespace YunKao.Tests;

public sealed class AiAnswerFormatterTests
{
    private static Question Q(string type, params string[] options) => new() { QuestionType = type, Options = [.. options] };

    [Theory]
    [InlineData("A", "A")]
    [InlineData("答案：B", "B")]
    [InlineData("A. g sinθ", "A")]
    [InlineData("选A", "A")]
    [InlineData("g cosθ", "B")]
    [InlineData("b", "B")]
    [InlineData("正确答案是C，因为……", "C")]
    [InlineData("g", "D")]
    public void Single_choice_keeps_only_the_option_letter(string raw, string expected) =>
        Assert.Equal(expected, AiAnswerFormatter.Normalize(Q("单选题", "A. g sinθ", "B. g cosθ", "C. g tanθ", "D. g"), raw));

    [Theory]
    [InlineData("A、C、D")]
    [InlineData("A,C,D")]
    [InlineData("DCA")]
    [InlineData("A C D")]
    [InlineData("A. 速度；C. 动量；D. 电场强度")]
    public void Multiple_choice_becomes_sorted_letters(string raw) =>
        Assert.Equal("ACD", AiAnswerFormatter.Normalize(Q("多选题", "A. 速度", "B. 功", "C. 动量", "D. 电场强度", "E. 电势"), raw));

    [Fact]
    public void Choice_text_matching_prefers_the_longer_option()
    {
        Question question = Q("单选题", "A. lived", "B. has lived", "C. had lived", "D. would live");
        Assert.Equal("C", AiAnswerFormatter.Normalize(question, "had lived"));
        Assert.Equal("A", AiAnswerFormatter.Normalize(question, "lived"));
        Assert.Equal("C", AiAnswerFormatter.Normalize(question, "Answer: C"));
    }

    [Theory]
    [InlineData("对", "对")]
    [InlineData("正确。", "对")]
    [InlineData("√", "对")]
    [InlineData("True", "对")]
    [InlineData("A", "对")]
    [InlineData("错误", "错")]
    [InlineData("不正确", "错")]
    [InlineData("×", "错")]
    [InlineData("B. 错", "错")]
    public void Judgment_becomes_dui_or_cuo(string raw, string expected) =>
        Assert.Equal(expected, AiAnswerFormatter.Normalize(Q("判断题", "A. 对", "B. 错"), raw));

    [Theory]
    [InlineData("0.5; 0.25", "0.5；0.25")]
    [InlineData("空1：消去；空2：乙烯", "消去；乙烯")]
    [InlineData("(1) 31.8MHz (2) 318KHz", "31.8MHz；318KHz")]
    [InlineData("①消去 ②乙烯", "消去；乙烯")]
    [InlineData("1  2  (0,0)", "1；2；(0,0)")]
    [InlineData("1\n2\n(0,0)", "1；2；(0,0)")]
    [InlineData("3.14", "3.14")]
    [InlineData("小于", "小于")]
    public void Fill_blanks_join_with_chinese_semicolon(string raw, string expected) =>
        Assert.Equal(expected, AiAnswerFormatter.Normalize(Q("填空题"), raw));

    [Fact]
    public void Open_questions_only_lose_the_answer_prefix()
    {
        Assert.Equal("f0=465kHz", AiAnswerFormatter.Normalize(Q("计算题"), "答案：f0=465kHz"));
        Assert.Equal("解：令 t = sin x", AiAnswerFormatter.Normalize(Q("计算题"), "解：令 t = sin x"));
    }

    [Fact]
    public void Unrecognised_choice_answer_is_kept_as_is() =>
        Assert.Equal("无法判断", AiAnswerFormatter.Normalize(Q("单选题", "A. 甲", "B. 乙"), "无法判断"));
}
