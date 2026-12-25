import Foundation

final class GvApiClient {
    var serverUrl: String
    var agentKey: String
    private(set) var lastStatusCode: Int = 0

    init(serverUrl: String, agentKey: String) {
        self.serverUrl = serverUrl.trimmingCharacters(in: CharacterSet(charactersIn: "/ "))
        self.agentKey = agentKey.trimmingCharacters(in: .whitespacesAndNewlines)
    }

    func request(method: String, path: String, body: [String: Any]? = nil) async -> [String: Any]? {
        let urlStr = path.hasPrefix("http") ? path : (serverUrl + path)
        guard let url = URL(string: urlStr) else {
            lastStatusCode = 0
            return nil
        }
        var req = URLRequest(url: url, timeoutInterval: 15)
        req.httpMethod = method
        req.setValue("GameVaultCompanion-iOS/2.1.0", forHTTPHeaderField: "User-Agent")
        req.setValue("application/json", forHTTPHeaderField: "Accept")
        if !agentKey.isEmpty {
            req.setValue(agentKey, forHTTPHeaderField: "X-GV-Agent-Key")
        }
        if method != "GET", let body = body {
            req.setValue("application/json; charset=utf-8", forHTTPHeaderField: "Content-Type")
            req.httpBody = try? JSONSerialization.data(withJSONObject: body)
        }
        do {
            let (data, resp) = try await URLSession.shared.data(for: req)
            let code = (resp as? HTTPURLResponse)?.statusCode ?? 500
            lastStatusCode = code
            return (try? JSONSerialization.jsonObject(with: data)) as? [String: Any]
        } catch {
            lastStatusCode = 0
            return nil
        }
    }
}
