using System.Text;
using WoodenHousesAPI.Services;

namespace WoodenHousesAPI.Tests.Unit;

public class MailAttachmentsTests
{
    private static readonly byte[] Zip  = [0x50, 0x4B, 0x03, 0x04, 0x14, 0x00];
    private static readonly byte[] Pdf  = Encoding.ASCII.GetBytes("%PDF-1.7\n");
    private static readonly byte[] Png  = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    [Theory]
    [InlineData("quote.pdf")]
    [InlineData("site-photo.jpg")]
    [InlineData("plan.dwg")]
    [InlineData("notes.txt")]
    public void Reject_AllowsOrdinaryFiles(string name) =>
        MailAttachments.Reject(name, Pdf).Should().BeNull();

    [Fact]
    public void Reject_AllowsImages() => MailAttachments.Reject("house.png", Png).Should().BeNull();

    [Theory]
    [InlineData("contract.docx")]
    [InlineData("budget.xlsx")]
    [InlineData("pitch.pptx")]
    [InlineData("letter.odt")]
    public void Reject_AllowsOfficeDocuments_ThoughTheyAreZipInside(string name) =>
        MailAttachments.Reject(name, Zip).Should().BeNull();

    [Theory]
    [InlineData("files.zip")]
    [InlineData("FILES.ZIP")]
    [InlineData("backup.rar")]
    [InlineData("backup.7z")]
    [InlineData("logs.tar.gz")]
    [InlineData("logs.tgz")]
    [InlineData("app.jar")]
    public void Reject_BlocksArchivesByExtension(string name) =>
        MailAttachments.Reject(name, Pdf).Should().Contain("can't be attached");

    [Theory]
    [InlineData("invoice.pdf")]
    [InlineData("photo.jpg")]
    [InlineData("noextension")]
    public void Reject_BlocksZipRenamedToSomethingElse(string name) =>
        MailAttachments.Reject(name, Zip).Should().Contain("zip archive in disguise");

    [Fact]
    public void Reject_BlocksRenamedRarAnd7zAndGzip()
    {
        MailAttachments.Reject("a.pdf", Encoding.ASCII.GetBytes("Rar!\x1A\x07")).Should().NotBeNull();
        MailAttachments.Reject("a.pdf", [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C]).Should().NotBeNull();
        MailAttachments.Reject("a.pdf", [0x1F, 0x8B, 0x08]).Should().NotBeNull();
    }

    [Fact]
    public void Reject_StripsClientPathFromName() =>
        MailAttachments.Reject(@"C:\temp\..\files.zip", Pdf).Should().Contain("\"files.zip\"");
}
