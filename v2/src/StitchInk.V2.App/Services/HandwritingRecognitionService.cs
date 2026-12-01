using System.Numerics;
using System.Windows;
using Windows.UI.Input.Inking;
using StitchInk.V2.App.Native;
using WinInkPoint = Windows.UI.Input.Inking.InkPoint;
using WinPoint = Windows.Foundation.Point;

namespace StitchInk.V2.App.Services;

public sealed record RecognitionOutcome(
    bool Succeeded,
    string Text,
    IReadOnlyList<string> Candidates,
    string? ErrorMessage = null);

/// <summary>
/// Converts selected native ink strokes into text using Windows built-in InkRecognizerContainer.
/// </summary>
internal static class HandwritingRecognitionService
{
    public static async Task<RecognitionOutcome> RecognizeStrokesAsync(IReadOnlyList<RustInkStrokeDto> strokes)
    {
        if (strokes.Count == 0)
        {
            return new RecognitionOutcome(false, string.Empty, [], "Không có nét chữ viết tay nào trong vùng chọn.");
        }

        try
        {
            var recognizer = new InkRecognizerContainer();
            var available = recognizer.GetRecognizers();
            if (available is null || available.Count == 0)
            {
                return new RecognitionOutcome(
                    false,
                    string.Empty,
                    [],
                    "Windows chưa cài gói nhận dạng chữ viết tay (Handwriting Recognizer).");
            }

            // Prefer Microsoft English / Vietnamese / Latin recognizer when multiple are installed
            var preferred = available.FirstOrDefault(r =>
                r.Name.Contains("Vietnamese", StringComparison.OrdinalIgnoreCase))
                ?? available.FirstOrDefault(r =>
                    r.Name.Contains("English", StringComparison.OrdinalIgnoreCase));
            if (preferred is not null)
            {
                recognizer.SetDefaultRecognizer(preferred);
            }

            var container = new InkStrokeContainer();
            var builder = new InkStrokeBuilder();
            foreach (var st in strokes)
            {
                if (st.Points.Count == 0) continue;
                var inkPts = new List<WinInkPoint>(st.Points.Count);
                foreach (var p in st.Points)
                {
                    inkPts.Add(new WinInkPoint(new WinPoint(p.X, p.Y), Math.Clamp(p.Pressure, 0.05f, 1.0f)));
                }
                if (inkPts.Count == 1)
                {
                    inkPts.Add(new WinInkPoint(new WinPoint(st.Points[0].X + 0.5, st.Points[0].Y + 0.5), 0.5f));
                }
                var winStroke = builder.CreateStrokeFromInkPoints(inkPts, Matrix3x2.Identity);
                container.AddStroke(winStroke);
            }

            if (container.GetStrokes().Count == 0)
            {
                return new RecognitionOutcome(false, string.Empty, [], "Các nét được chọn không hợp lệ để nhận dạng.");
            }

            var results = await recognizer.RecognizeAsync(container, InkRecognitionTarget.All);
            if (results is null || results.Count == 0)
            {
                return new RecognitionOutcome(false, string.Empty, [], "Không nhận dạng được chữ từ vùng đã chọn.");
            }

            var words = new List<string>(results.Count);
            var altLines = new List<string>();
            foreach (var res in results)
            {
                var cands = res.GetTextCandidates();
                if (cands is not null && cands.Count > 0)
                {
                    words.Add(cands[0]);
                    if (results.Count == 1)
                    {
                        altLines.AddRange(cands.Take(5));
                    }
                }
            }

            string joined = string.Join(" ", words).Trim();
            if (string.IsNullOrWhiteSpace(joined))
            {
                return new RecognitionOutcome(false, string.Empty, [], "Không có kết quả văn bản phù hợp.");
            }

            var distinctCands = altLines.Count > 0
                ? altLines.Distinct(StringComparer.Ordinal).ToList()
                : new List<string> { joined };

            return new RecognitionOutcome(true, joined, distinctCands);
        }
        catch (Exception ex)
        {
            return new RecognitionOutcome(false, string.Empty, [], $"Lỗi nhận dạng chữ viết: {ex.Message}");
        }
    }
}
