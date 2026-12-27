//
//  Alerts.swift
//  MeloNX
//
//  Created by Stossy11 on 04/07/2025.
//

import UIKit

func showAlert(_ viewController: UIViewController? = nil,
    title: String?,
    message: String?,
    actions: [(title: String, style: UIAlertAction.Style, handler: (() -> Void)?)]) {

    let presentOnMain = {
        let alert = UIAlertController(title: title, message: message, preferredStyle: .alert)

        for action in actions {
            let uiAction = UIAlertAction(title: action.title, style: action.style) { _ in
                action.handler?()
            }
            alert.addAction(uiAction)
        }

        let baseVC = viewController
            ?? AppDelegate.window?.rootViewController
            ?? UIApplication.shared.connectedScenes
                .compactMap { $0 as? UIWindowScene }
                .flatMap { $0.windows }
                .first(where: { $0.isKeyWindow })?
                .rootViewController

        guard var topVC = baseVC else {
            return
        }

        while let presented = topVC.presentedViewController {
            topVC = presented
        }

        topVC.present(alert, animated: true, completion: nil)
    }

    if Thread.isMainThread {
        presentOnMain()
    } else {
        DispatchQueue.main.async(execute: presentOnMain)
    }
}
