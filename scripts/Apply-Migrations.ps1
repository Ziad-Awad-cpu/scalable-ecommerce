param(
    [Parameter(Mandatory)]
    [ValidateSet('Catalog', 'Cart', 'Orders', 'Inventory', 'Payments', 'Notifications')]
    [string[]]$Database
)

$projects = @{
    Catalog       = 'src/Catalog.Api'
    Cart          = 'src/Cart.Api'
    Orders        = 'src/Orders.APi'
    Inventory     = 'src/Inventory.Api'
    Payments      = 'src/Payments.Api'
    Notifications = 'src/Notifications.Worker'
}

$repoRoot = Split-Path -Parent $PSScriptRoot

foreach ($name in $Database) {
    $key = "ConnectionStrings__$name"
    if ([string]::IsNullOrWhiteSpace([Environment]::GetEnvironmentVariable($key))) {
        throw "Set $key before applying migrations."
    }
}

foreach ($name in $Database) {
    $project = Join-Path $repoRoot $projects[$name]
    dotnet ef database update --project $project
    if ($LASTEXITCODE -ne 0) {
        throw "Migration failed for $name."
    }
}