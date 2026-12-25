import Foundation
import XCTest
import NocturneAlerts

final class CorpusScenarioTests: XCTestCase {
    private static let scenario = "sustained-basic-window"

    private static var corpusDirectory: URL {
        var url = URL(fileURLWithPath: #filePath)
        for _ in 0..<6 { url.deleteLastPathComponent() }
        return url.appendingPathComponent("tests/Parity/AlertEngineCorpus")
    }

    private func load(_ name: String) throws -> [String: Any] {
        let data = try Data(contentsOf: Self.corpusDirectory.appendingPathComponent(name))
        return try XCTUnwrap(try JSONSerialization.jsonObject(with: data) as? [String: Any])
    }

    private func decode(_ json: String) throws -> [String: Any] {
        try XCTUnwrap(try JSONSerialization.jsonObject(with: Data(json.utf8)) as? [String: Any])
    }

    private func encode(_ object: [String: Any]) throws -> String {
        String(decoding: try JSONSerialization.data(withJSONObject: object), as: UTF8.self)
    }

    func testVersionIsReported() {
        XCTAssertFalse(NocturneAlerts.version().isEmpty)
    }

    func testScenarioReplaysToItsSnapshotThreadingTimersAndTracker() throws {
        let scenario = try load("\(Self.scenario).json")
        let expected = try load("\(Self.scenario).expected.json")
        let rules = try XCTUnwrap(scenario["rules"] as? [[String: Any]])
        let ticks = try XCTUnwrap(scenario["ticks"] as? [[String: Any]])
        let expectedTicks = try XCTUnwrap(expected["ticks"] as? [[String: Any]])
        XCTAssertEqual(rules.count, 1)
        XCTAssertEqual(ticks.count, expectedTicks.count)

        var timers: [String: Any] = [:]
        var notTrue: [String: Any] = [:]
        var tracker: Any = NSNull()
        var transitions: [String] = []

        for (tick, expectedTick) in zip(ticks, expectedTicks) {
            var request: [String: Any] = [
                "schema_version": 1,
                "rule": rules[0],
                "context": try XCTUnwrap(tick["context"]),
                "now": try XCTUnwrap(tick["at"]),
                "timers": timers,
                "not_true": notTrue,
                "include_leaves": true,
            ]
            if !(tracker is NSNull) { request["tracker"] = tracker }

            let response = try decode(evaluate(requestJson: try encode(request)))
            XCTAssertEqual(response["ok"] as? Bool, true, "\(response)")

            let result = try XCTUnwrap(response["result"] as? NSDictionary)
            let expectedResult = try XCTUnwrap((expectedTick["rules"] as? [NSDictionary])?.first)
            // A snapshot pins `next_change_at` only by carrying it (the corpus README).
            let compared = NSMutableDictionary(dictionary: result)
            if expectedResult["next_change_at"] == nil { compared.removeObject(forKey: "next_change_at") }
            XCTAssertEqual(compared, expectedResult, "tick \(String(describing: tick["at"]))")

            transitions.append(try XCTUnwrap(result["transition"] as? String))
            timers = try XCTUnwrap(response["timers"] as? [String: Any])
            notTrue = try XCTUnwrap(response["not_true"] as? [String: Any])
            tracker = try XCTUnwrap(response["tracker"])
        }

        XCTAssertTrue(transitions.contains("opened"))
        XCTAssertTrue(transitions.contains("closed"))
    }

    /// Each lifecycle step is the tracker request it names with the tracker the previous response
    /// returned; its snapshot is the transition, or an evaluation's result, `malformed_policy`, and the tracker's state and
    /// lifecycle (the corpus README).
    func testLifecycleScenariosMatchTheirSnapshots() throws {
        let directory = Self.corpusDirectory.appendingPathComponent("lifecycle")
        let names = try FileManager.default.contentsOfDirectory(atPath: directory.path)
            .filter { $0.hasSuffix(".json") && !$0.hasSuffix(".expected.json") }
            .sorted()
        XCTAssertGreaterThanOrEqual(names.count, 20)

        for name in names {
            let scenario = try load("lifecycle/\(name)")
            let expected = try load("lifecycle/\(name.replacingOccurrences(of: ".json", with: ".expected.json"))")
            let steps = try XCTUnwrap(scenario["steps"] as? [[String: Any]])
            let expectedSteps = try XCTUnwrap(expected["steps"] as? [NSDictionary])
            XCTAssertEqual(steps.count, expectedSteps.count, name)

            var tracker: Any = NSNull()
            var timers: Any = [String: Any]()
            var notTrue: Any = [String: Any]()
            for (index, (step, expectedStep)) in zip(steps, expectedSteps).enumerated() {
                var request = step
                let call = try XCTUnwrap(request.removeValue(forKey: "call") as? String)
                request["schema_version"] = 1
                request["tracker"] = tracker
                if call == "evaluate" {
                    request["timers"] = timers
                    request["not_true"] = notTrue
                }
                let json = try encode(request)
                let raw: String
                switch call {
                case "evaluate": raw = evaluate(requestJson: json)
                case "tracker_process": raw = trackerProcess(requestJson: json)
                case "tracker_force_close": raw = trackerForceClose(requestJson: json)
                case "tracker_close_elapsed_hysteresis": raw = trackerCloseElapsedHysteresis(requestJson: json)
                case "tracker_act": raw = trackerAct(requestJson: json)
                default: return XCTFail("unknown call \(call) in \(name)")
                }
                let response = try decode(raw)
                XCTAssertEqual(response["ok"] as? Bool, true, "\(name) step \(index): \(response)")

                let returned = try XCTUnwrap(response["tracker"] as? [String: Any])
                let projected = NSMutableDictionary()
                if let flag = response["malformed_policy"] { projected["malformed_policy"] = flag }
                if call == "evaluate" {
                    projected["result"] = try XCTUnwrap(response["result"])
                    timers = try XCTUnwrap(response["timers"])
                    notTrue = try XCTUnwrap(response["not_true"])
                } else {
                    projected["transition"] = try XCTUnwrap(response["transition"])
                }
                projected["tracker"] = returned.filter {
                    ["state", "acknowledged_at", "snoozed_until", "snooze_count", "silenced_since",
                     "renotify_count", "renotify_from", "watched_until"].contains($0.key)
                }
                XCTAssertEqual(projected, expectedStep, "\(name) step \(index)")
                tracker = returned
            }
        }
    }
}
