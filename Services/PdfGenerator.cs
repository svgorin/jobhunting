using System;
using System.IO;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace JobHuntingAgent.Services
{
    public class TailoredCvModel
    {
        public string FullName { get; set; } = "Sergey Gorin";
        public string TargetPosition { get; set; } = string.Empty;
        public string TargetCompany { get; set; } = string.Empty;
        public string Email { get; set; } = "svgorin@gmail.com";
        public string Phone { get; set; } = "0410 844 864";
        public string Location { get; set; } = "Israel";
        public string LinkedIn { get; set; } = "linkedin.com/in/sergey-gorin";
        public string GitHub { get; set; } = "github.com/svgorin";
        public string Summary { get; set; } = string.Empty;
        public List<string> HighlightedSkills { get; set; } = new();
        public List<JobRoleExperience> Experience { get; set; } = new();
        public List<EducationEntry> Education { get; set; } = new();
        public string RawMarkdown { get; set; } = string.Empty;
    }

    public class TailoredCoverLetterModel
    {
        public string FullName { get; set; } = "Sergey Gorin";
        public string Email { get; set; } = "svgorin@gmail.com";
        public string Phone { get; set; } = "0410 844 864";
        public string Location { get; set; } = "Israel";
        public string LinkedIn { get; set; } = "linkedin.com/in/sergey-gorin";
        public string Date { get; set; } = DateTime.Now.ToString("dd MMMM yyyy");
        public string TargetCompany { get; set; } = string.Empty;
        public string TargetPosition { get; set; } = string.Empty;
        public string? RecruiterName { get; set; }
        public string Salutation { get; set; } = string.Empty;
        public List<string> Paragraphs { get; set; } = new();
        public string RawMarkdown { get; set; } = string.Empty;
    }

    public static class PdfGenerator
    {
        static PdfGenerator()
        {
            QuestPDF.Settings.License = LicenseType.Community;
        }

        public static void GenerateCvPdf(TailoredCvModel model, string outputPath)
        {
            var primaryColor = "#1a365d"; // Deep navy blue
            var accentColor = "#2b6cb0";  // Slate blue
            var textColor = "#2d3748";    // Dark charcoal
            var mutedColor = "#718096";

            Document.Create(container =>
            {
                container.Page(page =>
                {
                    page.Size(PageSizes.A4);
                    page.Margin(35);
                    page.DefaultTextStyle(x => x.FontSize(10).FontColor(textColor));

                    page.Header().Column(col =>
                    {
                        col.Item().Row(row =>
                        {
                            row.RelativeItem().Column(c =>
                            {
                                c.Item().Text(model.FullName).FontSize(24).Bold().FontColor(primaryColor);
                                c.Item().Text(model.TargetPosition).FontSize(13).FontColor(accentColor).SemiBold();
                            });

                            row.ConstantItem(220).AlignRight().Column(c =>
                            {
                                c.Item().Text($"Email: {model.Email}").FontSize(9).FontColor(mutedColor);
                                c.Item().Text($"Phone: {model.Phone}").FontSize(9).FontColor(mutedColor);
                                c.Item().Text($"Location: {model.Location}").FontSize(9).FontColor(mutedColor);
                                if (!string.IsNullOrEmpty(model.LinkedIn))
                                    c.Item().Text(model.LinkedIn).FontSize(9).FontColor(accentColor);
                            });
                        });

                        col.Item().PaddingVertical(8).LineHorizontal(1.5f).LineColor(primaryColor);
                    });

                    page.Content().PaddingTop(5).Column(col =>
                    {
                        // Summary
                        if (!string.IsNullOrWhiteSpace(model.Summary))
                        {
                            col.Item().Text("PROFESSIONAL SUMMARY").FontSize(11).Bold().FontColor(primaryColor);
                            col.Item().PaddingTop(3).PaddingBottom(10).Text(model.Summary).LineHeight(1.3f);
                        }

                        // Skills
                        if (model.HighlightedSkills != null && model.HighlightedSkills.Any())
                        {
                            col.Item().Text("CORE COMPETENCIES & TECH STACK").FontSize(11).Bold().FontColor(primaryColor);
                            col.Item().PaddingTop(3).PaddingBottom(10).Row(r =>
                            {
                                r.RelativeItem().Text(string.Join(" • ", model.HighlightedSkills)).SemiBold().FontColor(textColor);
                            });
                        }

                        // Experience
                        if (model.Experience != null && model.Experience.Any())
                        {
                            col.Item().Text("PROFESSIONAL EXPERIENCE").FontSize(11).Bold().FontColor(primaryColor);
                            col.Item().PaddingTop(4);

                            foreach (var exp in model.Experience)
                            {
                                col.Item().PaddingBottom(8).Column(expCol =>
                                {
                                    expCol.Item().Row(r =>
                                    {
                                        r.RelativeItem().Text(t =>
                                        {
                                            t.Span(exp.Role).Bold().FontSize(10.5f);
                                            t.Span($" — {exp.Company}").SemiBold().FontColor(accentColor);
                                        });
                                        r.AutoItem().Text(exp.Period).FontSize(9).Italic().FontColor(mutedColor);
                                    });

                                    if (exp.Technologies != null && exp.Technologies.Any())
                                    {
                                        expCol.Item().PaddingTop(1).Text($"Tech: {string.Join(", ", exp.Technologies)}").FontSize(8.5f).FontColor(mutedColor);
                                    }

                                    if (exp.Highlights != null && exp.Highlights.Any())
                                    {
                                        expCol.Item().PaddingTop(2).Column(hCol =>
                                        {
                                            foreach (var h in exp.Highlights)
                                            {
                                                hCol.Item().Row(hr =>
                                                {
                                                    hr.ConstantItem(12).Text("•").FontColor(accentColor);
                                                    hr.RelativeItem().Text(h).LineHeight(1.25f);
                                                });
                                            }
                                        });
                                    }
                                });
                            }
                        }

                        // Education
                        if (model.Education != null && model.Education.Any())
                        {
                            col.Item().PaddingTop(4).Text("EDUCATION & QUALIFICATIONS").FontSize(11).Bold().FontColor(primaryColor);
                            col.Item().PaddingTop(3).Column(eduCol =>
                            {
                                foreach (var edu in model.Education)
                                {
                                    eduCol.Item().Row(r =>
                                    {
                                        r.RelativeItem().Text($"{edu.Degree} — {edu.Institution}").SemiBold();
                                        r.AutoItem().Text(edu.Year).FontSize(9).FontColor(mutedColor);
                                    });
                                }
                            });
                        }
                    });

                    page.Footer().AlignCenter().Text(t =>
                    {
                        t.Span("Page ");
                        t.CurrentPageNumber();
                        t.Span(" of ");
                        t.TotalPages();
                    });
                });
            }).GeneratePdf(outputPath);
        }

        public static void GenerateCoverLetterPdf(TailoredCoverLetterModel model, string outputPath)
        {
            var primaryColor = "#1a365d";
            var accentColor = "#2b6cb0";
            var textColor = "#2d3748";
            var mutedColor = "#718096";

            Document.Create(container =>
            {
                container.Page(page =>
                {
                    page.Size(PageSizes.A4);
                    page.Margin(40);
                    page.DefaultTextStyle(x => x.FontSize(10.5f).FontColor(textColor).LineHeight(1.4f));

                    page.Header().Column(col =>
                    {
                        col.Item().Row(row =>
                        {
                            row.RelativeItem().Column(c =>
                            {
                                c.Item().Text(model.FullName).FontSize(22).Bold().FontColor(primaryColor);
                                c.Item().Text($"Application for {model.TargetPosition}").FontSize(12).SemiBold().FontColor(accentColor);
                            });

                            row.ConstantItem(200).AlignRight().Column(c =>
                            {
                                c.Item().Text(model.Email).FontSize(9).FontColor(mutedColor);
                                c.Item().Text(model.Phone).FontSize(9).FontColor(mutedColor);
                                c.Item().Text(model.Location).FontSize(9).FontColor(mutedColor);
                                if (!string.IsNullOrEmpty(model.LinkedIn))
                                    c.Item().Text(model.LinkedIn).FontSize(9).FontColor(accentColor);
                            });
                        });

                        col.Item().PaddingVertical(10).LineHorizontal(1.5f).LineColor(primaryColor);
                    });

                    page.Content().PaddingTop(10).Column(col =>
                    {
                        col.Item().Text(model.Date).FontSize(10).FontColor(mutedColor);
                        col.Item().PaddingTop(10).Column(recipientCol =>
                        {
                            if (!string.IsNullOrWhiteSpace(model.RecruiterName))
                            {
                                recipientCol.Item().Text(model.RecruiterName).SemiBold();
                            }
                            recipientCol.Item().Text($"Hiring Team for {model.TargetPosition}").SemiBold();
                            recipientCol.Item().Text(model.TargetCompany).Bold().FontColor(primaryColor);
                        });

                        string salutation = string.IsNullOrWhiteSpace(model.Salutation)
                            ? (!string.IsNullOrWhiteSpace(model.RecruiterName) ? $"Dear {model.RecruiterName}," : $"Dear Hiring Team at {model.TargetCompany},")
                            : model.Salutation;

                        col.Item().PaddingTop(15).Text(salutation).SemiBold();

                        foreach (var paragraph in model.Paragraphs)
                        {
                            col.Item().PaddingTop(10).Text(paragraph);
                        }

                        col.Item().PaddingTop(20).Text("Sincerely,").SemiBold();
                        col.Item().PaddingTop(15).Text(model.FullName).Bold().FontSize(11).FontColor(primaryColor);
                    });

                    page.Footer().AlignCenter().Text(t =>
                    {
                        t.Span($"{model.FullName} • Cover Letter for {model.TargetCompany}");
                    });
                });
            }).GeneratePdf(outputPath);
        }
    }
}
