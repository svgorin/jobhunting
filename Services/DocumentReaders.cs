using System;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using UglyToad.PdfPig;

namespace JobHuntingAgent.Services
{
    public static class DocumentReaders
    {
        public static string ReadDocumentText(string filePath)
        {
            if (!File.Exists(filePath))
            {
                throw new FileNotFoundException($"File not found: {filePath}");
            }

            string extension = Path.GetExtension(filePath).ToLowerInvariant();
            return extension switch
            {
                ".docx" => ReadDocx(filePath),
                ".pdf" => ReadPdf(filePath),
                ".html" or ".htm" => ReadCleanHtml(File.ReadAllText(filePath, Encoding.UTF8)),
                _ => File.ReadAllText(filePath, Encoding.UTF8)
            };
        }

        public static string ReadDocx(string filePath)
        {
            using var wordDoc = WordprocessingDocument.Open(filePath, false);
            var body = wordDoc.MainDocumentPart?.Document?.Body;
            if (body == null) return string.Empty;

            var sb = new StringBuilder();
            foreach (var element in body.Elements())
            {
                if (element is Paragraph p)
                {
                    string text = p.InnerText.Trim();
                    if (!string.IsNullOrEmpty(text))
                    {
                        sb.AppendLine(text);
                    }
                }
                else if (element is Table t)
                {
                    foreach (var row in t.Elements<TableRow>())
                    {
                        var cells = new List<string>();
                        foreach (var cell in row.Elements<TableCell>())
                        {
                            cells.Add(cell.InnerText.Trim());
                        }
                        if (cells.Any(c => !string.IsNullOrEmpty(c)))
                        {
                            sb.AppendLine(string.Join(" | ", cells));
                        }
                    }
                    sb.AppendLine();
                }
            }

            return sb.ToString().Trim();
        }

        public static string ReadPdf(string filePath)
        {
            var sb = new StringBuilder();
            using var pdfDoc = PdfDocument.Open(filePath);
            foreach (var page in pdfDoc.GetPages())
            {
                sb.AppendLine(page.Text);
            }
            return sb.ToString().Trim();
        }

        public static string ReadCleanHtml(string html)
        {
            if (string.IsNullOrWhiteSpace(html)) return string.Empty;

            // Remove scripts and style blocks
            string clean = Regex.Replace(html, @"<script[^>]*>[\s\S]*?</script>", " ", RegexOptions.IgnoreCase);
            clean = Regex.Replace(clean, @"<style[^>]*>[\s\S]*?</style>", " ", RegexOptions.IgnoreCase);
            clean = Regex.Replace(clean, @"<noscript[^>]*>[\s\S]*?</noscript>", " ", RegexOptions.IgnoreCase);
            clean = Regex.Replace(clean, @"<svg[^>]*>[\s\S]*?</svg>", " ", RegexOptions.IgnoreCase);

            // Replace breaks and paragraphs with newlines
            clean = Regex.Replace(clean, @"<(br|p|div|h[1-6]|li|tr)[^>]*>", "\n", RegexOptions.IgnoreCase);

            // Strip remaining tags
            clean = Regex.Replace(clean, @"<[^>]+>", " ");

            // Decode HTML entities
            clean = WebUtility.HtmlDecode(clean);

            // Collapse whitespace
            clean = Regex.Replace(clean, @"[ \t]+", " ");
            clean = Regex.Replace(clean, @"\n\s*\n\s*\n+", "\n\n");

            return clean.Trim();
        }
    }
}
