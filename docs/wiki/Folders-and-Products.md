# Folders and Products

The page **Products** shows your products, grouped by folder. A product is the top of a tree of sensors and
has its own keys and members. A folder groups products that one team works with, so that chats, people and
defaults are set once for all of them.

## What you see

Each folder is a block with its color, description, products and chats. Products that are in no folder are in
the last block, **Other products**.

| Column | Meaning |
|---|---|
| **Name** | Type into the field to filter. A Manager opens the settings with a click. |
| **Managers** | Who may change the product |
| **Last update** | When the product last got a value. A warning sign means that nothing has come for a long time. |

You see the products you have a role on. Only an administrator can add a product or a folder here; a Manager
can change what they manage.

## Add a product

Choose **Add product** and type a name. The product gets a first access key, `DefaultKey`, and shows up in the
tree. To send data to it, see [Choose a Source](Choose-a-Source).

One product per application or per team works well. Sensors can be moved between products later, see
[Sensor Paths, Moves and Aliases](Sensor-Paths-Moves-and-Aliases).

## Settings of a product

Choose the product's name, or **Edit** in the menu at the end of its row.

| Section | What you set there |
|---|---|
| **Name**, **Description** | The name is the first part of every sensor path. After renaming, check alert templates and dashboard templates that use the old name. |
| **Chat(s)** | Where alerts of the product go when they have no chat of their own, see [Chats](Chats) |
| **Members** | Who may see or change the product, see [Users, Roles and SSO](Users-Roles-and-SSO) |
| **HSM Agent** | **Download agent** and **Download Linux probe**: bundles that already have the address and a key |
| **Agent sensor groups** | Which groups of sensors the [Windows agent](Windows-Agent) sends |
| **Dump password** | The password of [crash dump](Large-Files-and-Dumps) archives |
| **Access keys** | The keys of this product, see [Access Keys](Access-Keys) |

How long history is kept, and the silence rule of the whole product, are not here. Open the product in the
tree on **Home** and choose the pencil next to its name.

## Make a folder

1. Choose **Add folder**. Give it a name and, if you like, a description and a color.
2. Under **Products** choose the products to put into it. **Save**.
3. The other tabs open now:

| Tab | What you set there |
|---|---|
| **General** | Name, description, color, products |
| **Settings** | Defaults for the products: how long history is kept, when a silent sensor is removed, and after what time without data a sensor counts as silent |
| **Chats** | The chats that products of this folder may send to, and the default one |
| **Users** | Roles on the folder. They cover all its products. |

Later the pencil next to the folder's name opens the same page.

Products take a default from the folder where their own setting is **From parent**. A folder is not part of a
sensor's path, so programs that send data do not notice it.

## Move a product to another folder

In the menu at the end of the product's row choose **Move to ...** and the folder.

**A move changes who can see the product.** Members of the new folder get their folder role on it, and members
of the old folder lose theirs. Alerts that use **From parent** go to the chats of the new folder.

## Remove a product or a folder

| What you remove | What happens |
|---|---|
| **A product** (menu, **Remove**) | All its sensors, their history, alerts and keys are deleted. This cannot be undone. |
| **A folder** (its page, **Remove**) | The products stay, with their history, under **Other products**. Roles and chats that came from the folder no longer apply. |

## See also

- [Concepts](Concepts)
- [Storage and Retention](Storage-and-Retention)
- [Alert Templates](Alert-Templates), which work on a folder
