import unittest
from production_services import select_services


class ProductionServiceSelectionTests(unittest.TestCase):
    def document(self):
        return {"services": {name: {} for name in (
            "sqlserver", "redis", "auth-service", "club-service", "activity-service",
            "admin-service", "api-gateway")}}

    def test_optional_tools_are_excluded_even_when_their_profile_is_enabled(self):
        document = self.document()
        document["services"]["demo-data-seeder"] = {"profiles": ["demo"]}
        document["services"]["qa-tool"] = {"profiles": ["qa"]}
        self.assertEqual(list(self.document()["services"]), select_services(document))

    def test_known_demo_seeder_cannot_run_when_its_profile_marker_is_accidentally_removed(self):
        document = self.document()
        document["services"]["demo-data-seeder"] = {}
        self.assertNotIn("demo-data-seeder", select_services(document))

    def test_required_service_cannot_silently_become_a_profiled_optional_tool(self):
        document = self.document()
        document["services"]["activity-service"]["profiles"] = ["optional"]
        with self.assertRaises(ValueError):
            select_services(document)

    def test_invalid_compose_document_is_not_an_empty_success(self):
        with self.assertRaises(ValueError):
            select_services({})


if __name__ == "__main__":
    unittest.main()
