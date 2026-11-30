namespace Flow.Launcher.SearchFilters;

internal enum QueryFilterId
{
    File,
    Folder,
    Path,
    Size,
    DateModified,
    DateCreated,
    Extension,
    DateAccessed,
    Hidden,
    NameMatch,
    CaseSensitive,
    Content
}

internal enum QueryFilterGroup
{
    Kind,
    Path,
    Size,
    DateModified,
    DateCreated,
    Extension,
    DateAccessed,
    Hidden,
    NameMatch,
    CaseSensitive,
    Content
}

internal enum QueryFilterApplyMode
{
    Set,
    Toggle,
    Clear
}
