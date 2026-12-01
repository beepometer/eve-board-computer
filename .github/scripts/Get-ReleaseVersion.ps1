param([string] $Tag = $env:GITHUB_REF_NAME)

if ($Tag -cnotmatch '\Av(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\z') {
    throw 'Release tags must use vMAJOR.MINOR.PATCH'
}
return $Tag.Substring(1)
