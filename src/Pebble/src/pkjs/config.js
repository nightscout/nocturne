// The settings page, built by Clay on the phone.

var settings = require('./settings');

var SettingKey = settings.SettingKey;
var ItemId = settings.ItemId;
var UnitsSetting = settings.UnitsSetting;

var items = [
  {
    type: 'heading',
    defaultValue: 'Nocturne'
  },
  {
    type: 'section',
    items: [
      {
        type: 'input',
        messageKey: SettingKey.ServerUrl,
        label: 'Nocturne server',
        description: 'For example, you.nocturne.run. You approve the sign-in in your browser.',
        attributes: {
          placeholder: 'you.nocturne.run',
          // Not type `url`: that refuses to save an address without its scheme.
          type: 'text',
          inputmode: 'url',
          autocapitalize: 'off',
          autocorrect: 'off'
        }
      },
      {
        type: 'button',
        id: ItemId.SignInButton,
        defaultValue: 'Sign in'
      },
      {
        type: 'text',
        id: ItemId.SignInStatus,
        defaultValue: ''
      },
      {
        type: 'select',
        messageKey: SettingKey.Units,
        label: 'Glucose units',
        defaultValue: UnitsSetting.Server,
        options: [
          { label: 'Same as the server', value: UnitsSetting.Server },
          { label: 'mmol/L', value: UnitsSetting.Mmol },
          { label: 'mg/dL', value: UnitsSetting.MgDl }
        ]
      },
      {
        type: 'toggle',
        messageKey: SettingKey.SignOut,
        label: 'Sign out when I save',
        defaultValue: false
      }
    ]
  },
  {
    type: 'text',
    defaultValue: 'If you use Prelude on Android, it sends glucose and alerts to the watch. ' +
      'You do not need a server here for that.'
  },
  {
    type: 'submit',
    defaultValue: 'Save'
  }
];

// The toggles that need scopes of their own: { key, feature, name }, `name` as the settings page
// says it after "To".
var features = [];

module.exports = { items: items, features: features };
