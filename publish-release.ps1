# Pushes a release: tags the current commit with the <Version> in Redirepl.csproj and pushes the
# tag, which is what the release workflow triggers on. Everything after that happens in CI.

$localChanges = git status --short
if ( $null -ne $localChanges ) {
    Write-Output "Uncommitted changes detected, aborting release."
    Exit 1
}

git fetch origin
$remoteChanges = git log HEAD..origin/main --oneline
if ( $null -ne $remoteChanges ) {
    Write-Output "The main branch is out of date, aborting release."
    Exit 2
}

$csproj = [xml](Get-Content ./Redirepl/Redirepl.csproj)
# Select the <Version> node directly rather than walking $csproj.Project.PropertyGroup, which is an
# array once the project grows a second PropertyGroup and would yield a blank entry that
# interpolates into the tag name as a stray trailing space.
$version = $csproj.SelectSingleNode('//Project/PropertyGroup/Version').InnerText.Trim()

# Checked here rather than left as a reminder, because the release workflow reads this same section
# and only discovers it is missing after the tag is pushed — at which point the tag has to be
# deleted locally and on the remote before a second attempt.
$changelog = Get-Content -Raw ./CHANGELOG.md
if ( $changelog -notmatch "(?m)^## Release $([regex]::Escape($version))[ \t]*$" ) {
    Write-Output "CHANGELOG.md has no '## Release $version' section, and it becomes the GitHub release notes. Aborting."
    Exit 3
}

$existingTag = git tag --list "v$version"
if ( $null -ne $existingTag ) {
    Write-Output "Tag v$version already exists; bump <Version> in Redirepl.csproj. Aborting."
    Exit 4
}

Write-Output "Press Enter to create tag ""v$version"" and publish native binaries to GitHub releases"
Read-Host

git tag "v$version"
git push origin "v$version"
