using System;
using Yanshuai.Messages.Core;

namespace Yanshuai.Messages.Tests
{
    public static class MarkdownSyntaxTests
    {
        public static void Register()
        {
            Runner.Add("Markdown 结构", "无前导竖线表格与转义竖线正确解析", delegate
            {
                Check.True(MarkdownSyntax.IsTableAlignmentRow("--- | :---: | ---:"), "对齐行");
                var cells = MarkdownSyntax.SplitTableRow("名称 | 值 | 备注");
                Check.EqualInt(3, cells.Count, "无前导竖线分三列");
                Check.Equal("名称", cells[0], "第一列");
                Check.Equal("备注", cells[2], "第三列");
                cells = MarkdownSyntax.SplitTableRow("| A\\|B | `x|y` | C |");
                Check.EqualInt(3, cells.Count, "转义与代码内竖线不分列");
                Check.Equal("A|B", cells[0], "转义竖线还原");
                Check.Equal("`x|y`", cells[1], "代码内竖线保留");
            });

            Runner.Add("Markdown 结构", "段落硬换行与普通软换行区分", delegate
            {
                string joined = MarkdownSyntax.JoinParagraphLines(new[] { "第一行  ", "第二行", "第三行\\" });
                Check.Equal("第一行\n第二行 第三行\n", joined, "两空格与反斜杠都是硬换行");
                Check.Equal("第一行 第二行", MarkdownSyntax.JoinParagraphLines(new[] { "第一行", "第二行" }), "普通换行拼空格");
            });

            Runner.Add("Markdown 结构", "引用式链接定义与三种引用形式可解析", delegate
            {
                string label;
                string url;
                Check.True(MarkdownSyntax.TryParseLinkDefinition("[site]: https://example.test \"标题\"", out label, out url), "链接定义");
                Check.Equal("site", label, "标签");
                Check.Equal("https://example.test", url, "地址去掉标题");
                int end;
                string text;
                string reference;
                Check.True(MarkdownSyntax.TryParseReferenceLink("看 [站点][site]", 2, out end, out text, out reference), "完整引用");
                Check.Equal("站点", text, "显示文本");
                Check.Equal("site", reference, "引用键");
                Check.True(MarkdownSyntax.TryParseReferenceLink("看 [site][]", 2, out end, out text, out reference), "折叠引用");
                Check.Equal("", reference, "折叠引用使用显示文本作键");
                Check.True(MarkdownSyntax.TryParseReferenceLink("看 [site]", 2, out end, out text, out reference), "快捷引用");
                Check.Equal("site", text, "快捷引用标签");
            });
        }
    }
}
