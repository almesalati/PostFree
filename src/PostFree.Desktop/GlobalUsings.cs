// The shared view-models (linked into the Avalonia app too) name these without a namespace; each app aliases its own type.
global using ICommand = System.Windows.Input.ICommand;
global using TextDocument = ICSharpCode.AvalonEdit.Document.TextDocument;
