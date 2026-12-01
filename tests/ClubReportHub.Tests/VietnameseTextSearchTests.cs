using ClubReportHub.Shared.Experience;
using Xunit;

namespace ClubReportHub.Tests;

public sealed class VietnameseTextSearchTests
{
    [Theory]
    [InlineData("Câu lạc bộ Tiếng Anh & Truyền thông", "tieng anh", true)]
    [InlineData("Câu lạc bộ Cộng đồng", "cong dong", true)]
    [InlineData("Hội thảo Định hướng Nghề nghiệp", "dinh huong", true)]
    [InlineData("Đại hội Khởi nghiệp FPTU", "DAI HOI KHOI NGHIEP", true)]
    [InlineData("Câu lạc bộ Đọc sách Hà Nội", "câu lạc bộ đọc sách", true)]
    [InlineData("Câu lạc bộ Tiếng Anh", "robotics", false)]
    [InlineData("Anything", "", true)]
    [InlineData(null, "test", false)]
    public void ContainsIgnoreDiacritics_MatchesVietnameseTextAccurately(string? source, string? query, bool expected)
    {
        Assert.Equal(expected, VietnameseTextSearch.ContainsIgnoreDiacritics(source, query));
    }
}
