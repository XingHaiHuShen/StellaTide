"""Build the local Apple silicon diagnostic kit with Python 3.10+ and .NET 10."""

from mac_kit import ROOT, create_kit


if __name__ == "__main__":
    project = ROOT / "tools" / "StellaTide.MacCheck" / "StellaTide.MacCheck.csproj"
    create_kit(project, "mac-check", "StellaTide-MacCheck", "StellaTide-MacCheck")
