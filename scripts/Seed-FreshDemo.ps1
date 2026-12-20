param(
    [Parameter(Mandatory)]
    [string]$ComposeProject
)

$catalogContainer = docker compose -p $ComposeProject ps -q catalog-db
$inventoryContainer = docker compose -p $ComposeProject ps -q inventory-db

if (-not $catalogContainer -or -not $inventoryContainer) {
    throw "Start catalog-db and inventory-db in Compose project '$ComposeProject' first."
}

$productId = @'
INSERT INTO "Products" ("Name", "Price", "Currency")
SELECT 'Demo Checkout Product', 100, 'EGP'
WHERE NOT EXISTS (
    SELECT 1 FROM "Products" WHERE "Name" = 'Demo Checkout Product'
);

SELECT "Id" FROM "Products" WHERE "Name" = 'Demo Checkout Product';
'@ | docker exec -i $catalogContainer psql -qAt -U catalog -d catalog -v ON_ERROR_STOP=1

if ($LASTEXITCODE -ne 0 -or @($productId).Count -ne 1 -or $productId -notmatch '^[1-9][0-9]*$') {
    throw 'Catalog did not return exactly one demo product ID.'
}

@'
INSERT INTO "StockItems" ("ProductId", "OnHandQuantity", "ReservedQuantity")
VALUES (:product_id, 5, 0)
ON CONFLICT ("ProductId") DO NOTHING;

SELECT "ProductId", "OnHandQuantity", "ReservedQuantity"
FROM "StockItems"
WHERE "ProductId" = :product_id;
'@ | docker exec -i $inventoryContainer psql -U inventory -d inventory -v ON_ERROR_STOP=1 -v "product_id=$productId"

if ($LASTEXITCODE -ne 0) {
    throw 'Could not seed demo stock.'
}