"""Reads the tables of the Vector MSI read-only (nothing is installed) to see what it does.

Usage: python -I inspect-msi.py <path-to-msi>
"""
import sys
import warnings

warnings.filterwarnings("ignore", category=DeprecationWarning)
import msilib  # noqa: E402  (Python <= 3.12, Windows only)

db = msilib.OpenDatabase(sys.argv[1], msilib.MSIDBOPEN_READONLY)


def query(sql):
    view = db.OpenView(sql)
    view.Execute(None)
    rows = []
    while True:
        try:
            rec = view.Fetch()
        except msilib.MSIError:
            break
        if rec is None:
            break
        rows.append([rec.GetString(i) for i in range(1, rec.GetFieldCount() + 1)])
    view.Close()
    return rows


tables = [r[0] for r in query("SELECT `Name` FROM `_Tables`")]
print("tables:", ", ".join(sorted(tables)))
for table in ("ServiceInstall", "ServiceControl", "File", "Directory", "Component",
              "Environment", "CustomAction", "Registry", "CreateFolder"):
    if table not in tables:
        print(f"--- {table}: (no such table)")
        continue
    print(f"--- {table}")
    for row in query(f"SELECT * FROM `{table}`"):
        print("  " + " | ".join(row))
print("--- Property (selected)")
for name, value in query("SELECT `Property`, `Value` FROM `Property`"):
    if name in ("ProductName", "ProductVersion", "Manufacturer", "ALLUSERS", "UpgradeCode",
                "ProductCode", "ARPNOMODIFY", "WIXUI_INSTALLDIR", "MSIINSTALLPERUSER"):
        print(f"  {name} = {value}")
