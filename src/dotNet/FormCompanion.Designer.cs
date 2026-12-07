namespace DesktopAICompanion
{
    partial class FormCompanion
    {
        /// <summary>
        /// Required designer variable.
        /// </summary>
        private System.ComponentModel.IContainer components = null;

        /// <summary>
        /// Clean up any resources being used.
        /// </summary>
        /// <param name="disposing">true if managed resources should be disposed; otherwise, false.</param>
        protected override void Dispose(bool disposing)
        {
            if (disposing && pictureBox1 != null)
            {
                // The bitmap is borrowed from Xml's shared sprite store.
                pictureBox1.Image = null;
                lastLayeredFrame = null;
                _pushedFrame = null;
            }
            if (disposing && _debugMenu != null)
            {
                _debugMenu.Dispose();   // the debug right-click menu, rebuilt on each open
                _debugMenu = null;
            }
            if (disposing && (components != null))
            {
                components.Dispose();
            }
            base.Dispose(disposing);
        }

        #region Windows Form Designer generated code

        /// <summary>
        /// Required method for Designer support - do not modify
        /// the contents of this method with the code editor.
        /// </summary>
        private void InitializeComponent()
        {
			this.components = new System.ComponentModel.Container();
			this.timer1 = new System.Windows.Forms.Timer(this.components);
			this.pictureBox1 = new System.Windows.Forms.PictureBox();
			((System.ComponentModel.ISupportInitialize)(this.pictureBox1)).BeginInit();
			this.SuspendLayout();
			// timer1
			// 
			this.timer1.Tick += new System.EventHandler(this.Timer1_Tick);
			// 
			// pictureBox1
			// 
			this.pictureBox1.Cursor = System.Windows.Forms.Cursors.SizeAll;
			this.pictureBox1.ImageLocation = "";
			this.pictureBox1.Location = new System.Drawing.Point(0, 0);
			this.pictureBox1.Margin = new System.Windows.Forms.Padding(0);
			this.pictureBox1.Name = "pictureBox1";
			this.pictureBox1.Size = new System.Drawing.Size(40, 40);
			this.pictureBox1.TabIndex = 3;
			this.pictureBox1.TabStop = false;
			this.pictureBox1.Click += new System.EventHandler(this.PictureBox1_Click);
			this.pictureBox1.DoubleClick += new System.EventHandler(this.pictureBox1_DoubleClick);
			this.pictureBox1.MouseDown += new System.Windows.Forms.MouseEventHandler(this.PictureBox1_MouseDown);
			this.pictureBox1.MouseUp += new System.Windows.Forms.MouseEventHandler(this.PictureBox1_MouseUp);
			// 
			// FormCompanion
			// 
			this.AllowDrop = true;
			this.AutoScaleDimensions = new System.Drawing.SizeF(96F, 96F);
			this.AutoScaleMode = System.Windows.Forms.AutoScaleMode.Dpi;
			this.BackColor = System.Drawing.Color.Magenta;
			this.ClientSize = new System.Drawing.Size(40, 40);
			this.ControlBox = false;
			this.Controls.Add(this.pictureBox1);
			this.FormBorderStyle = System.Windows.Forms.FormBorderStyle.None;
			// No Icon (F272): the border is None, ShowIcon is false, the window is a tool window off the
			// taskbar, so the HICON the designer deserialised from the resx per spawn was never shown.
			this.MaximizeBox = false;
			this.MinimizeBox = false;
			this.Name = "FormCompanion";
			this.ShowIcon = false;
			this.ShowInTaskbar = false;
			this.Text = "Sheep";
			// No TopMost (N-followups-01): the window is topmost by its own style (CreateParams) and every change goes
			// through FormCompanion.ApplyTopMost. A set flag makes Form.CreateHandle run its activating setter and
			// Form.SetVisibleCore focus the pet each time it is shown.
			this.TransparencyKey = System.Drawing.Color.Magenta;
			this.FormClosed += new System.Windows.Forms.FormClosedEventHandler(this.Form2_FormClosed);
			this.DragDrop += new System.Windows.Forms.DragEventHandler(this.Form2_DragDrop);
			this.DragEnter += new System.Windows.Forms.DragEventHandler(this.Form2_DragEnter);
			((System.ComponentModel.ISupportInitialize)(this.pictureBox1)).EndInit();
			this.ResumeLayout(false);

        }

        #endregion

        private System.Windows.Forms.Timer timer1;
        private System.Windows.Forms.PictureBox pictureBox1;
    }
}
