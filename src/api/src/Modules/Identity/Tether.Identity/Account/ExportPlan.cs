using System.Globalization;
using Tether.SharedKernel.Account;

namespace Tether.Identity.Account;

/// <summary>
/// Every page path of one export, decided from the ordered item list before anything is written (layout <c>tether.export.v1</c>): course
/// folders <c>courses/cNN-&lt;slug&gt;/</c> numbered in course order from 01, lecture pages <c>lNNN-&lt;UTC date&gt;-&lt;slug&gt;.html</c> numbered
/// per course from 001, syllabus pages <c>syllabus-N.html</c> numbered per course from 1. A lecture or syllabus whose course is not in the list
/// (cannot happen in one snapshot, as both cascade with their course) goes to folder <c>c00-</c>. Names come from counters, dates and
/// <see cref="ExportLayout.Slug"/>, never from a raw title.
/// </summary>
internal sealed class ExportPlan
{
    private readonly Dictionary<Guid, (string Folder, string Name)> _courses = new();
    private readonly Dictionary<(ExportItemKind, Guid), string> _pages = new();

    public static ExportPlan For(IReadOnlyList<ExportItem> items)
    {
        var plan = new ExportPlan();
        var n = 0;
        foreach (var c in items.Where(i => i.Kind == ExportItemKind.Course))
            plan._courses[c.Id] = ($"courses/c{++n:00}-{ExportLayout.Slug(c.TitleForSlug)}", c.TitleForSlug is { Length: > 0 } t ? t : "Untitled course");
        var lectures = new Dictionary<string, int>();
        var syllabi = new Dictionary<string, int>();
        foreach (var i in items.Where(i => i.Kind != ExportItemKind.Course))
        {
            var folder = i.ParentId is { } p && plan._courses.TryGetValue(p, out var c) ? c.Folder : "courses/c00-";
            if (i.Kind == ExportItemKind.Lecture)
            {
                var k = lectures[folder] = lectures.GetValueOrDefault(folder) + 1;
                var date = (i.Date ?? DateOnly.MinValue).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                plan._pages[(i.Kind, i.Id)] = $"{folder}/l{k:000}-{date}-{ExportLayout.Slug(i.TitleForSlug)}.html";
            }
            else
            {
                var k = syllabi[folder] = syllabi.GetValueOrDefault(folder) + 1;
                plan._pages[(i.Kind, i.Id)] = $"{folder}/syllabus-{k}.html";
            }
        }
        return plan;
    }

    public string PagePath(ExportItem item) => _pages[(item.Kind, item.Id)];

    public string CourseName(Guid? courseId) => courseId is { } id && _courses.TryGetValue(id, out var c) ? c.Name : "No course";
}
