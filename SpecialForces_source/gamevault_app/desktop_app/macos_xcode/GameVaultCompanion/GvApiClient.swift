import Foundation

final class GvApiClient {
    var serverUrl: String
    var agentKey: String
    private(set) var lastOk: Bool = false

    init(serverUrl: String, agentKey: String) {
        self.serverUrl = serverUrl.trimmingCharacters(in: CharacterSet(charactersIn: "/"))
        self.agentKey = agentKey
    }

    func request(method: String, path: String, body: [String: Any]? = nil) async -> [String: Any]? {
        let urlStr = path.hasPrefix("http") ? path : (serverUrl + path)
        guard let url = URL(string: urlStr) else { return nil }
        var req = URLRequest(url: url, timeoutInterval: 15)
        req.httpMethod = method
        req.setValue("GameVaultCompanion-macOS/2.1.0", forHTTPHeaderField: "User-Agent")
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
            lastOk = (200...299).contains(code)
            return (try? JSONSerialization.jsonObject(with: data)) as? [String: Any]
        } catch {
            lastOk = false
            return nil
        }
    }
}
