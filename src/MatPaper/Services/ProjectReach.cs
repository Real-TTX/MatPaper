using MatPaper.Data;

namespace MatPaper.Services;

/// <summary>
/// A project shows its documents to everybody it is shared with, from the moment a document is in it. What nobody has looked at yet (the learning, MatAi, a
/// guessed recipient) therefore only goes into a project that shows it to nobody new.
/// </summary>
public static class ProjectReach
{
    /// <summary>
    /// For a document of everybody the common projects (the name of a private one would be read by all), else those of the owner that are neither common nor shared.
    /// </summary>
    public static IQueryable<Project> ThatKeepToThemselves(this IQueryable<Project> projects, Document document)
    {
        var (isCommon, ownerId) = (document.IsCommon, document.OwnerId);
        return projects.Where(p => p.UpdateState != UpdateState.Deleted
            && (isCommon
                ? p.IsCommon
                : ownerId != null && p.OwnerId == ownerId && !p.IsCommon && !p.Shares.Any(s => s.UpdateState != UpdateState.Deleted)));
    }
}
