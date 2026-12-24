using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Win11DesktopApp.Models;

namespace Win11DesktopApp.Services
{
    // Apart from the prompts for the documents: the server uses those, and it knows no PDF forms.
    public static partial class AIScanPrompts
    {
        public static string GetPdfFieldMappingPrompt(
            IEnumerable<PdfFormFieldBinding> fields,
            IEnumerable<TagEntry> tags)
        {
            var fieldList = fields
                .Where(f => !string.IsNullOrWhiteSpace(f.FieldName) || !string.IsNullOrWhiteSpace(f.DecodedFieldName) || !string.IsNullOrWhiteSpace(f.NearbyText))
                .OrderBy(f => f.Page)
                .ThenBy(f => f.Y)
                .ThenBy(f => f.X)
                .ToList();

            var tagList = tags
                .Where(t => !string.IsNullOrWhiteSpace(t.Tag))
                .OrderBy(t => t.Category)
                .ThenBy(t => t.Tag, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var prompt = new StringBuilder();
            prompt.AppendLine("You are a PDF form field mapping assistant for a Czech employment agency.");
            prompt.AppendLine("You analyze PDF form fields and suggest ONLY template text built from the provided tag catalog.");
            prompt.AppendLine();
            prompt.AppendLine("STRICT RULES:");
            prompt.AppendLine("- Use ONLY tags from the provided catalog.");
            prompt.AppendLine("- NEVER invent new tag names.");
            prompt.AppendLine("- Suggest mappings ONLY for empty fields (fields with no current template text).");
            prompt.AppendLine("- Field names are often Czech or Slovak. Translate mentally before matching.");
            prompt.AppendLine("- Prefer decoded_field_name and nearby_text over raw technical field_name if raw name looks broken or encoded.");
            prompt.AppendLine("- You MAY compose multiple tags into one field if the field logically requires multiple data parts.");
            prompt.AppendLine("- Prefer the SMALLEST correct data unit. Do NOT default to full address if the field asks only for street, city, ZIP, country, passport number, etc.");
            prompt.AppendLine("- If a field asks for passport number and issuing country, suggest those two parts only.");
            prompt.AppendLine("- If a match is weak but still useful, return it with confidence = low instead of omitting it.");
            prompt.AppendLine("- Omit the field only if there is truly no sensible suggestion.");
            prompt.AppendLine("- confidence must be one of: high, medium, low.");
            prompt.AppendLine();
            prompt.AppendLine("FORM FIELDS (from PDF):");
            for (var i = 0; i < fieldList.Count; i++)
            {
                var field = fieldList[i];
                var currentText = string.IsNullOrWhiteSpace(field.TemplateText) ? "currently empty" : $"currently: {field.TemplateText}";
                prompt.AppendLine($"{i + 1}. raw_field_name: \"{field.FieldName}\"");
                prompt.AppendLine($"   decoded_field_name: \"{field.DecodedFieldName}\"");
                prompt.AppendLine($"   nearby_text: \"{field.NearbyText}\"");
                prompt.AppendLine($"   meta: ({field.FieldType}, P{Math.Max(1, field.Page + 1)} X:{Math.Round(field.X)} Y:{Math.Round(field.Y)}) - {currentText}");
            }

            prompt.AppendLine();
            prompt.AppendLine("AVAILABLE TAGS:");
            foreach (var tag in tagList)
                prompt.AppendLine($"- ${{{tag.Tag}}} — {tag.Description}");

            prompt.AppendLine();
            prompt.AppendLine("Return ONLY a valid JSON array. Each element must have:");
            prompt.AppendLine("  field_name       - exact PDF field name");
            prompt.AppendLine("  suggested_text   - exact template text to insert, may contain one OR multiple tags");
            prompt.AppendLine("  tags_used        - array of tag names used inside suggested_text");
            prompt.AppendLine("  reason           - short human explanation");
            prompt.AppendLine("  confidence       - high / medium / low");
            prompt.AppendLine();
            prompt.AppendLine("Example:");
            prompt.AppendLine("[");
            prompt.AppendLine("  {");
            prompt.AppendLine("    \"field_name\": \"Jméno\",");
            prompt.AppendLine("    \"suggested_text\": \"${EMPLOYEE_FirstName}\",");
            prompt.AppendLine("    \"tags_used\": [\"EMPLOYEE_FirstName\"],");
            prompt.AppendLine("    \"reason\": \"Field label Jméno means first name.\",");
            prompt.AppendLine("    \"confidence\": \"high\"");
            prompt.AppendLine("  },");
            prompt.AppendLine("  {");
            prompt.AppendLine("    \"field_name\": \"Ulice a číslo\",");
            prompt.AppendLine("    \"suggested_text\": \"${EMPLOYEE_LocalAddress_Street} ${EMPLOYEE_LocalAddress_Number}\",");
            prompt.AppendLine("    \"tags_used\": [\"EMPLOYEE_LocalAddress_Street\", \"EMPLOYEE_LocalAddress_Number\"],");
            prompt.AppendLine("    \"reason\": \"Field asks for street and number, not full address.\",");
            prompt.AppendLine("    \"confidence\": \"high\"");
            prompt.AppendLine("  }");
            prompt.AppendLine("]");

            return prompt.ToString();
        }
    }
}
