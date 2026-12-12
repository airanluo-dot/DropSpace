import DropSpaceCore

extension QuickAction {
    var labelResource: String {
        switch self {
        case .hashSha256: "ActionHashSha256.Text"
        case .compressZip: "ActionCompressZip.Text"
        case .generateQr: "ActionGenerateQr.Text"
        case .resizeImage: "ActionResizeImageMenuItem.Text"
        case .convertImage: "ActionConvertImage.Text"
        case .stripMetadata: "ActionStripMetadata.Text"
        case .open: "OpenItemButton.Content"
        case .showInFolder: "ShowInFolderMenuItem.Text"
        case .copy: "CopyItemButton.Content"
        case .copyPath: "RetrievalCopyPath.Content"
        case .preview: "PreviewItemMenuItem.Text"
        case .sendToDevice: "SendToDeviceAction.Text"
        case .nearbyLink: "CreateNearbyLinkAction.Text"
        case .internetLink: "CreateSecureInternetLinkAction.Text"
        }
    }

    var symbol: String {
        switch self {
        case .open: "arrow.up.forward.square"
        case .showInFolder: "folder"
        case .copy: "doc.on.doc"
        case .copyPath: "doc.on.clipboard"
        case .preview: "eye"
        case .hashSha256: "number"
        case .compressZip: "doc.zipper"
        case .generateQr: "qrcode"
        case .resizeImage: "arrow.up.left.and.arrow.down.right"
        case .convertImage: "photo.on.rectangle"
        case .stripMetadata: "eraser"
        case .sendToDevice: "paperplane"
        case .nearbyLink: "link"
        case .internetLink: "lock.shield"
        }
    }
}
